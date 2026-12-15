using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Haetae
{
    /// <summary>One line the runner reported.</summary>
    public sealed class DynEvent
    {
        public string Kind;      // CALL, PAYLOAD, ENTRY, EXC, TIMEOUT, SKIP, INFO, DONE, FATAL
        public string Mode;      // CALL: emulated | pass
        public string Api;
        public string Caller;    // "Assembly|Type::Method"
        public string Phase;     // which automatic entry point it happened in
        public string Entry;
        public string[] Args = new string[0];
        public PackageItem Item; // the file this event came from (null if unknown)

        public string ArgText { get { return string.Join(", ", Args); } }
    }

    public sealed class DynamicReport
    {
        public readonly List<DynEvent> Events = new List<DynEvent>();
        public readonly List<string> Compiled = new List<string>();
        public readonly List<KeyValuePair<string, string>> NotRun = new List<KeyValuePair<string, string>>(); // file path, reason
        public readonly List<string> Notes = new List<string>();
        public int Entries, Rewritten, Payloads, Tampered;
        public bool Contained, TimedOut, Finished;
        public string Error;
        public double Seconds;
    }

    public sealed class DynamicOptions
    {
        public string UnityData;          // .../Editor/Data
        public string RunnerSource;       // .../com.haetae.editor/Runner~
        public string CacheDir;           // where the runner build and work folders go
        public List<string> ExtraRefs = new List<string>(); // the project's VRChat SDK and other DLLs (helps compilation)
        public bool Contain = true;       // false only for tests
        public int TimeoutMs = 60000;
        public long MemoryBytes = 1536L << 20;
        public bool KeepWork;
    }

    /// <summary>
    /// Dynamic analysis: compiles the package code, runs it in an isolated sandbox, and records what it tries to do.
    /// Dangerous calls (programs, network, files, registry, native) are replaced by IL rewriting and never actually happen.
    /// Even if something slips through the rewriting, the AppContainer and Job object block network, file and child-process access.
    /// </summary>
    public static class DynamicAnalyzer
    {
        public static DynamicReport Run(ScanReport report, DynamicOptions o, Action<string> progress)
        {
            var dr = new DynamicReport { Contained = o.Contain };
            var sw = Stopwatch.StartNew();
            string work = null;
            try
            {
                if (!Sandbox.Supported) throw new Exception(Loc.T("실행해 보기는 Windows 10 이상에서만 됩니다."));
                var tc = Toolchain.Find(o.UnityData);
                Directory.CreateDirectory(o.CacheDir);

                Say(progress, Loc.T("검사용 실행기 준비 중"));
                var runnerDll = EnsureRunner(tc, o);

                work = Path.Combine(o.CacheDir, "run-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
                var src = Path.Combine(work, "src");
                var pkg = Path.Combine(work, "pkg");
                var refs = Path.Combine(work, "refs");
                foreach (var d in new[] { src, pkg, refs, Path.Combine(work, "tmp") }) Directory.CreateDirectory(d);

                // 1) Package DLLs (managed only)
                var dllByAsm = new Dictionary<string, PackageItem>(StringComparer.OrdinalIgnoreCase);
                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var it in report.Items)
                {
                    if (it.Kind != ItemKind.ManagedDll || it.Content == null || !it.ContentComplete || Hidden(it.Path)) continue;
                    // Never use the name from the package as is: it could contain "..\" or a backslash and escape the work folder.
                    var name = SafeName(it.FileName, ".dll");
                    if (!usedNames.Add(name)) { dr.NotRun.Add(new KeyValuePair<string, string>(it.Path, Loc.T("같은 이름의 DLL이 이미 있음"))); continue; }
                    File.WriteAllBytes(Inside(pkg, name), it.Content);
                    dllByAsm[Path.GetFileNameWithoutExtension(name)] = it;
                }

                // 2) Scripts → one assembly
                var scripts = new Dictionary<string, PackageItem>(StringComparer.OrdinalIgnoreCase);
                int n = 0;
                foreach (var it in report.Items)
                {
                    if (it.Kind != ItemKind.Script || it.Content == null || Hidden(it.Path)) continue;
                    if (!it.ContentComplete) { dr.NotRun.Add(new KeyValuePair<string, string>(it.Path, Loc.T("파일이 너무 큼"))); continue; }
                    var file = (n++).ToString("D4") + "_" + SafeName(it.FileName, ".cs");
                    File.WriteAllText(Inside(src, file), ScriptAnalyzer.Decode(it.Content), new UTF8Encoding(false));
                    scripts[file] = it;
                }

                var refList = new List<string>();
                refList.AddRange(Directory.GetFiles(Path.Combine(tc.Data, "Managed", "UnityEngine"), "*.dll").Where(f => !Path.GetFileName(f).StartsWith("Unity.Cecil")));
                foreach (var r in o.ExtraRefs)
                {
                    if (!File.Exists(r) || !IsManaged(r)) continue;
                    var dst = Path.Combine(refs, Path.GetFileName(r));
                    if (File.Exists(dst) || File.Exists(Path.Combine(pkg, Path.GetFileName(r)))) continue;
                    File.Copy(r, dst);
                    refList.Add(dst);
                }

                if (scripts.Count > 0)
                {
                    Say(progress, Loc.T("스크립트 ") + scripts.Count + Loc.T("개 컴파일 중"));
                    Compile(tc, o, work, scripts, refList, dr);
                }

                var lines = new List<string>(refList);
                lines.Add("dir:" + tc.MonoApi);
                lines.Add("dir:" + Path.Combine(tc.MonoApi, "Facades"));
                File.WriteAllLines(Path.Combine(work, "refs.txt"), lines);
                File.WriteAllLines(Path.Combine(work, "paths.txt"), report.Items.Where(i => i.Kind != ItemKind.Folder).Select(i => i.Path));
            WriteAssets(report, work);

                if (Directory.GetFiles(pkg, "*.dll").Length == 0)
                {
                    dr.Notes.Add(Loc.T("실행해 볼 코드가 없습니다."));
                    dr.Finished = true;
                    return dr;
                }

                // 3) Run
                Say(progress, Loc.T("격리된 곳에서 실행해 보는 중"));
                var typeMap = TypeMap(scripts);
                var pending = new List<string>();
                var nonce = Guid.NewGuid().ToString("N");
                var env = Env(work);
                env["HAETAE_NONCE"] = nonce;
                var res = Sandbox.Run(tc.Dotnet, Q(runnerDll) + " " + Q(work), work, env,
                    new[] { Path.GetDirectoryName(runnerDll) }, new[] { work }, o.Contain, o.TimeoutMs, o.MemoryBytes,
                    line => { lock (pending) pending.Add(line); });
                dr.TimedOut = res.TimedOut;
                // Only lines carrying this run's random tag are trusted. Anything else was printed by the package code itself.
                int forged = 0;
                foreach (var l in pending)
                {
                    if (l.StartsWith(nonce + "\t", StringComparison.Ordinal)) Parse(l.Substring(nonce.Length + 1), dr);
                    else if (l.Length > 0) forged++;
                }
                if (forged > 0) dr.Tampered += forged;
                if (!dr.Finished && !dr.TimedOut && dr.Error == null)
                    dr.Error = Loc.T("실행기가 중간에 멈췄습니다 (종료 코드 ") + res.ExitCode + Loc.T("). 메모리 제한을 넘었거나 코드가 실행기를 강제로 끝냈을 수 있습니다.");
                if (dr.TimedOut) dr.Notes.Add(Loc.T("제한 시간(") + (o.TimeoutMs / 1000) + Loc.T("초) 안에 끝나지 않아 멈췄습니다."));

                Attribute(dr, report, typeMap, dllByAsm);
                ToFindings(dr, report);
                SortFindings(report);
            }
            catch (Exception e)
            {
                dr.Error = e.Message;
            }
            finally
            {
                dr.Seconds = sw.Elapsed.TotalSeconds;
                if (work != null && !o.KeepWork) { try { SafeDelete(work); } catch { } }
            }
            return dr;
        }

        static void Say(Action<string> p, string s) { if (p != null) p(s); }

        /// <summary>
        /// The package's own small data files (config.json and the like), so code that reads "its own" files after import
        /// sees what a real import would give it. Stored under Haetae's own numbered names; package paths are only data in assets.txt.
        /// </summary>
        /// <summary>True for "", or a path (or its .meta) that this package itself puts into the project.</summary>
        static bool OwnPath(ScanReport report, string a)
        {
            if (string.IsNullOrEmpty(a) || a == ".meta") return true;
            var s = a.Replace('\\', '/');
            const string root = "C:/Users/sandbox/Project/";
            if (s.StartsWith(root, StringComparison.OrdinalIgnoreCase)) s = s.Substring(root.Length);
            if (s.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 5);
            s = s.TrimEnd('/');
            return report.Items.Any(i => string.Equals(i.Path, s, StringComparison.OrdinalIgnoreCase));
        }

        static void WriteAssets(ScanReport report, string work)
        {
            var dir = Path.Combine(work, "assets");
            Directory.CreateDirectory(dir);
            var lines = new List<string>();
            long total = 0;
            int n = 0;
            foreach (var it in report.Items)
            {
                if (it.Kind == ItemKind.Folder || string.IsNullOrEmpty(it.Guid) || string.IsNullOrEmpty(it.Path)) continue;
                if (it.Path.IndexOfAny(new[] { '\t', '\r', '\n' }) >= 0 || it.Guid.IndexOfAny(new[] { '\t', '\r', '\n' }) >= 0) continue;
                string file = "";
                bool data = it.Kind != ItemKind.Script && it.Kind != ItemKind.ManagedDll && it.Kind != ItemKind.NativeBinary && it.Kind != ItemKind.Executable && it.Kind != ItemKind.NestedPackage;
                if (data && it.Content != null && it.ContentComplete && it.Content.Length <= (1 << 20) && total + it.Content.Length <= (16 << 20))
                {
                    file = (n++).ToString("D5") + ".bin";
                    File.WriteAllBytes(Inside(dir, file), it.Content);
                    total += it.Content.Length;
                }
                lines.Add(it.Guid + "\t" + it.Path + "\t" + file);
            }
            File.WriteAllLines(Path.Combine(work, "assets.txt"), lines);
        }

        static string SafeName(string name, string ext)
        {
            var s = Regex.Replace(name ?? "", @"[^A-Za-z0-9_.\-]", "_").Trim('.');
            if (s.Length == 0 || s.Length > 80) s = "f" + Math.Abs((name ?? "").GetHashCode()).ToString();
            if (!s.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) s += ext;
            return s;
        }

        /// <summary>A path that is guaranteed to stay inside dir.</summary>
        static string Inside(string dir, string name)
        {
            var full = Path.GetFullPath(Path.Combine(dir, name));
            var root = Path.GetFullPath(dir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new Exception(Loc.T("작업 폴더 밖을 가리키는 파일 이름: ") + name);
            return full;
        }

        /// <summary>
        /// Deletes the work folder. Code in the sandbox can create junctions (directory links) inside it, and following one could delete
        /// the user's files, so we never descend into a link: the link itself is removed and nothing it points to is touched.
        /// </summary>
        public static void SafeDelete(string dir)
        {
            var info = new DirectoryInfo(dir);
            if (!info.Exists) return;
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) { info.Delete(false); return; }
            foreach (var e in info.GetFileSystemInfos())
            {
                if ((e.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if (e is DirectoryInfo) ((DirectoryInfo)e).Delete(false); else { e.Attributes = FileAttributes.Normal; e.Delete(); }
                }
                else if (e is DirectoryInfo) SafeDelete(e.FullName);
                else { e.Attributes = FileAttributes.Normal; e.Delete(); }
            }
            info.Delete(false);
        }
        static string Q(string s) { return "\"" + s + "\""; }

        static bool Hidden(string path)
        {
            // Unity does not compile folders ending in "~" or starting with "."
            foreach (var part in (path ?? "").Split('/'))
                if (part.EndsWith("~") || (part.StartsWith(".") && part.Length > 1)) return true;
            return false;
        }

        static Dictionary<string, string> Env(string work)
        {
            var tmp = Path.Combine(work, "tmp");
            return new Dictionary<string, string>
            {
                { "SystemRoot", Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows" },
                { "TEMP", tmp }, { "TMP", tmp }, { "USERPROFILE", tmp }, { "LOCALAPPDATA", tmp }, { "APPDATA", tmp },
                { "DOTNET_NOLOGO", "1" }, { "DOTNET_CLI_TELEMETRY_OPTOUT", "1" }, { "DOTNET_gcServer", "0" },
                { "DOTNET_GCHeapHardLimit", "0x40000000" }, { "DOTNET_TieredPGO", "0" },
            };
        }

        // ───── Tool locations ─────

        sealed class Toolchain
        {
            public string Data, Dotnet, Csc, Cecil, MonoApi, Framework;

            public static Toolchain Find(string data)
            {
                var t = new Toolchain { Data = data };
                t.Dotnet = Path.Combine(data, "NetCoreRuntime", "dotnet.exe");
                t.Csc = Path.Combine(data, "DotNetSdkRoslyn", "csc.dll");
                t.Cecil = Path.Combine(data, "Managed", "UnityEngine", "Unity.Cecil.dll");
                if (!File.Exists(t.Cecil)) t.Cecil = Path.Combine(data, "Managed", "Unity.Cecil.dll");
                t.MonoApi = Path.Combine(data, "MonoBleedingEdge", "lib", "mono", "4.7.1-api");
                var fw = Path.Combine(data, "NetCoreRuntime", "shared", "Microsoft.NETCore.App");
                if (Directory.Exists(fw)) t.Framework = Directory.GetDirectories(fw).OrderBy(d => d).LastOrDefault();
                foreach (var f in new[] { t.Dotnet, t.Csc, t.Cecil })
                    if (!File.Exists(f)) throw new Exception(Loc.T("Unity에 들어 있는 도구를 찾지 못했습니다: ") + f);
                if (t.Framework == null || !Directory.Exists(t.MonoApi)) throw new Exception(Loc.T("Unity의 .NET 런타임을 찾지 못했습니다."));
                return t;
            }

            public string FrameworkVersion { get { return Path.GetFileName(Framework); } }
        }

        // ───── Runner build (our own code, so it is not sandboxed) ─────

        static string EnsureRunner(Toolchain tc, DynamicOptions o)
        {
            var sources = Directory.GetFiles(Path.GetFullPath(o.RunnerSource), "*.cs").OrderBy(f => f, StringComparer.Ordinal).ToArray();
            if (sources.Length == 0) throw new Exception(Loc.T("실행기 소스가 없습니다: ") + o.RunnerSource);
            string hash;
            using (var h = SHA256.Create())
            {
                var all = new MemoryStream();
                foreach (var f in sources) { var b = File.ReadAllBytes(f); all.Write(b, 0, b.Length); }
                var tag = Encoding.UTF8.GetBytes(tc.Data + "|" + tc.FrameworkVersion);
                all.Write(tag, 0, tag.Length);
                hash = BitConverter.ToString(h.ComputeHash(all.ToArray())).Replace("-", "").Substring(0, 16).ToLowerInvariant();
            }
            var dir = Path.Combine(o.CacheDir, "runner-" + hash);
            var dll = Path.Combine(dir, "HaetaeRunner.dll");
            if (File.Exists(dll)) return dll;

            var build = dir + ".build";
            if (Directory.Exists(build)) SafeDelete(build);
            Directory.CreateDirectory(build);
            var rsp = new StringBuilder();
            rsp.AppendLine("-nologo -nostdlib -target:exe -optimize+ -langversion:latest -nowarn:CS1701,CS1702,CS8632 -preferreduilang:en-US");
            rsp.AppendLine("-out:" + Q(Path.Combine(build, "HaetaeRunner.dll")));
            foreach (var r in Directory.GetFiles(tc.Framework, "*.dll"))
                if (IsManaged(r)) rsp.AppendLine("-r:" + Q(r));
            rsp.AppendLine("-r:" + Q(tc.Cecil));
            foreach (var s in sources) rsp.AppendLine(Q(s));
            var rspPath = Path.Combine(build, "build.rsp");
            File.WriteAllText(rspPath, rsp.ToString());
            var log = new StringBuilder();
            var res = Sandbox.Run(tc.Dotnet, Q(tc.Csc) + " -noconfig " + Q("@" + rspPath), build, Env(build), null, null, false, 120000, 0,
                l => { lock (log) log.AppendLine(l); });
            if (res.ExitCode != 0 || !File.Exists(Path.Combine(build, "HaetaeRunner.dll")))
                throw new Exception(Loc.T("실행기를 컴파일하지 못했습니다:\n") + log);
            File.Copy(tc.Cecil, Path.Combine(build, Path.GetFileName(tc.Cecil)), true);
            File.WriteAllText(Path.Combine(build, "HaetaeRunner.runtimeconfig.json"),
                "{\"runtimeOptions\":{\"tfm\":\"net6.0\",\"framework\":{\"name\":\"Microsoft.NETCore.App\",\"version\":\"" + tc.FrameworkVersion + "\"}," +
                "\"configProperties\":{\"System.Globalization.Invariant\":true,\"System.GC.Concurrent\":false}}}");
            File.Delete(rspPath);
            if (Directory.Exists(dir)) SafeDelete(dir);
            Directory.Move(build, dir);
            return dll;
        }

        /// <summary>
        /// Whether the PE file has a .NET (CLR) header. We read the header ourselves instead of using the runtime's assembly loader
        /// (Mono can't read newer metadata, and untrusted files shouldn't go into the loader anyway).
        /// </summary>
        static bool IsManaged(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var br = new BinaryReader(fs))
                {
                    if (fs.Length < 0x200 || br.ReadUInt16() != 0x5A4D) return false;
                    fs.Position = 0x3C;
                    uint pe = br.ReadUInt32();
                    if (pe > fs.Length - 0x100) return false;
                    fs.Position = pe;
                    if (br.ReadUInt32() != 0x4550) return false;
                    fs.Position = pe + 24;
                    ushort magic = br.ReadUInt16();
                    long dirs = pe + 24 + (magic == 0x20B ? 112 : 96);
                    fs.Position = dirs + 14 * 8;
                    return br.ReadUInt32() != 0 && br.ReadUInt32() != 0;
                }
            }
            catch { return false; }
        }

        // ───── Package script compilation (inside the sandbox; files that fail to compile are left out and retried) ─────

        static readonly Regex ErrRx = new Regex(@"^(?<file>[^(\r\n]+?)\((?<line>\d+),\d+\):\s*error\s+(?<code>CS\d+):\s*(?<msg>.*)$", RegexOptions.Compiled);

        static readonly string[] Defines =
        {
            "UNITY_EDITOR", "UNITY_EDITOR_WIN", "UNITY_EDITOR_64", "UNITY_STANDALONE_WIN", "UNITY_STANDALONE", "UNITY_64",
            "UNITY_5_3_OR_NEWER", "UNITY_5_4_OR_NEWER", "UNITY_5_5_OR_NEWER", "UNITY_5_6_OR_NEWER", "UNITY_2017_1_OR_NEWER",
            "UNITY_2018_1_OR_NEWER", "UNITY_2018_3_OR_NEWER", "UNITY_2018_4_OR_NEWER", "UNITY_2019_1_OR_NEWER", "UNITY_2019_3_OR_NEWER",
            "UNITY_2019_4_OR_NEWER", "UNITY_2020_1_OR_NEWER", "UNITY_2020_3_OR_NEWER", "UNITY_2021_1_OR_NEWER", "UNITY_2021_3_OR_NEWER",
            "UNITY_2022_1_OR_NEWER", "UNITY_2022_2_OR_NEWER", "UNITY_2022_3_OR_NEWER", "UNITY_2022_3", "UNITY_2022",
            "NET_4_6", "NET_STANDARD_2_0", "NET_STANDARD", "CSHARP_7_3_OR_NEWER", "ENABLE_MONO", "ENABLE_UNITYWEBREQUEST",
            "VRC_SDK_VRCSDK3", "UDON",
        };

        static void Compile(Toolchain tc, DynamicOptions o, string work, Dictionary<string, PackageItem> scripts, List<string> refList, DynamicReport dr)
        {
            var src = Path.Combine(work, "src");
            var pkg = Path.Combine(work, "pkg");
            var outDll = Path.Combine(pkg, "Haetae.Package.dll");
            var active = new HashSet<string>(scripts.Keys, StringComparer.OrdinalIgnoreCase);
            var missingLibs = new SortedSet<string>(StringComparer.Ordinal);
            for (int round = 0; round < 6 && active.Count > 0; round++)
            {
                var rsp = new StringBuilder();
                rsp.AppendLine("-nologo -nostdlib -target:library -unsafe+ -deterministic -langversion:9 -warn:0 -nowarn:CS1701,CS1702 -preferreduilang:en-US");
                rsp.AppendLine("-out:" + Q(outDll));
                rsp.AppendLine("-define:" + string.Join(";", Defines));
                rsp.AppendLine("-r:" + Q(Path.Combine(tc.MonoApi, "mscorlib.dll")));
                foreach (var r in Directory.GetFiles(tc.MonoApi, "*.dll"))
                    if (!r.EndsWith("mscorlib.dll", StringComparison.OrdinalIgnoreCase)) rsp.AppendLine("-r:" + Q(r));
                rsp.AppendLine("-r:" + Q(Path.Combine(tc.MonoApi, "Facades", "netstandard.dll")));
                foreach (var r in refList) rsp.AppendLine("-r:" + Q(r));
                foreach (var d in Directory.GetFiles(pkg, "*.dll"))
                    if (!d.Equals(outDll, StringComparison.OrdinalIgnoreCase)) rsp.AppendLine("-r:" + Q(d));
                foreach (var f in active) rsp.AppendLine(Q(Path.Combine(src, f)));
                var rspPath = Path.Combine(work, "compile.rsp");
                File.WriteAllText(rspPath, rsp.ToString());

                var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var other = new StringBuilder();
                var res = Sandbox.Run(tc.Dotnet, Q(tc.Csc) + " -noconfig " + Q("@" + rspPath), work, Env(work),
                    new[] { work }, new[] { work }, o.Contain, 180000, o.MemoryBytes, l =>
                    {
                        var m = ErrRx.Match(l.Trim());
                        lock (errors)
                        {
                            if (m.Success)
                            {
                                var f = Path.GetFileName(m.Groups["file"].Value);
                                if (!errors.ContainsKey(f)) errors[f] = m.Groups["code"].Value + ": " + m.Groups["msg"].Value;
                            }
                            else if (l.Contains("error")) other.AppendLine(l);
                        }
                    });
                if (res.ExitCode == 0 && File.Exists(outDll))
                {
                    foreach (var f in active) dr.Compiled.Add(scripts[f].Path);
                    return;
                }
                if (res.TimedOut) { dr.Notes.Add(Loc.T("컴파일이 제한 시간 안에 끝나지 않았습니다.")); break; }
                var bad = errors.Keys.Where(active.Contains).ToList();
                if (bad.Count == 0) { dr.Notes.Add(Loc.T("컴파일하지 못했습니다: ") + Short(other.ToString())); break; }
                foreach (var f in bad)
                {
                    active.Remove(f);
                    var lib = MissingLibrary(errors[f]);
                    if (lib != null) missingLibs.Add(lib);
                    dr.NotRun.Add(new KeyValuePair<string, string>(scripts[f].Path, lib != null
                        ? Loc.T("이 프로젝트에 없는 라이브러리를 씀: ") + lib
                        : Loc.T("컴파일 안 됨 (") + Short(errors[f]) + ")"));
                }
            }
            foreach (var f in active) dr.NotRun.Add(new KeyValuePair<string, string>(scripts[f].Path, Loc.T("다른 파일과 함께 컴파일되지 못함")));
            if (missingLibs.Count > 0)
                dr.Notes.Add(Loc.T("이 프로젝트에 없는 라이브러리(") + string.Join(", ", missingLibs) + Loc.T(")를 쓰는 스크립트는 실행해 보지 못했습니다. 그 라이브러리가 들어 있는 프로젝트에서 열면 더 많이 확인할 수 있습니다."));
            if (File.Exists(outDll)) File.Delete(outDll);
        }

        static readonly Regex NotFoundRx = new Regex(@"^CS0246: The type or namespace name '(?<name>[\w.]+)'", RegexOptions.Compiled);
        static readonly Regex NotInNsRx = new Regex(@"^CS0234: The type or namespace name '(?<name>\w+)' does not exist in the namespace '(?<ns>[\w.]+)'", RegexOptions.Compiled);

        /// <summary>For "type or namespace not found" errors, the library name the script needs; otherwise null.</summary>
        static string MissingLibrary(string error)
        {
            var m = NotInNsRx.Match(error);
            if (m.Success) return m.Groups["ns"].Value + "." + m.Groups["name"].Value;
            m = NotFoundRx.Match(error);
            return m.Success ? m.Groups["name"].Value : null;
        }

        static string Short(string s)
        {
            s = (s ?? "").Trim();
            return s.Length > 160 ? s.Substring(0, 160) + "…" : s;
        }

        // ───── Interpreting the results ─────

        static string Unescape(string s)
        {
            if (s.IndexOf('\\') < 0) return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] != '\\' || i + 1 >= s.Length) { sb.Append(s[i]); continue; }
                var c = s[++i];
                sb.Append(c == 't' ? '\t' : c == 'n' ? '\n' : c == 'r' ? '\r' : c);
            }
            return sb.ToString();
        }

        static void Parse(string line, DynamicReport dr)
        {
            var f = line.Split('\t').Select(Unescape).ToArray();
            if (f.Length == 0) return;
            Func<int, string> at = i => i < f.Length ? f[i] : "";
            var e = new DynEvent { Kind = f[0] };
            Action<string> entry = s =>
            {
                var p = (s ?? "").Split('\u001f');
                e.Phase = Loc.Prefixed(p[0]);
                e.Entry = p.Length > 1 ? p[1] : "";
            };
            switch (e.Kind)
            {
                case "CALL":
                    e.Mode = at(1); e.Api = at(2).Replace(" (등록)", Loc.T(" (등록)")); e.Caller = at(3); entry(at(4));
                    e.Args = at(5).Length == 0 ? new string[0] : at(5).Split('\u001f');
                    break;
                case "PAYLOAD":
                    dr.Payloads++;
                    e.Api = "Assembly.Load(byte[])"; e.Caller = at(3); entry(at(4));
                    e.Args = new[] { "sha256 " + at(1), at(2) + " bytes" };
                    break;
                case "ENTRY": dr.Entries++; e.Phase = Loc.Prefixed(at(1)); e.Entry = at(2); break;
                case "EXC": e.Api = at(1); e.Args = new[] { at(2) }; entry(at(3)); e.Caller = at(4); break;
                case "TIMEOUT": e.Phase = Loc.Prefixed(at(1)); e.Entry = at(2); break;
                case "SKIP": e.Api = at(1); e.Args = new[] { Loc.Prefixed(at(2)) }; dr.NotRun.Add(new KeyValuePair<string, string>(Loc.Prefixed(at(1)), Loc.Prefixed(at(2)))); break;
                case "TAMPER": dr.Tampered++; e.Api = at(1); e.Caller = at(2); entry(at(3)); break;
                case "INFO":
                    if (at(1) == "rewritten") { int r; int.TryParse(at(2), out r); dr.Rewritten = r; }
                    return;
                case "DONE": dr.Finished = true; return;
                case "FATAL": dr.Error = "실행기 오류: " + at(1) + " " + Short(at(2)); return;
                default: return;
            }
            dr.Events.Add(e);
        }

        static Dictionary<string, PackageItem> TypeMap(Dictionary<string, PackageItem> scripts)
        {
            var map = new Dictionary<string, PackageItem>();
            var rx = new Regex(@"\b(class|struct|interface|enum|record)\s+(@?\w+)");
            foreach (var it in scripts.Values)
            {
                var text = ScriptAnalyzer.Decode(it.Content);
                foreach (Match m in rx.Matches(text))
                {
                    var name = m.Groups[2].Value.TrimStart('@');
                    if (!map.ContainsKey(name)) map[name] = it;
                }
            }
            return map;
        }

        static void Attribute(DynamicReport dr, ScanReport report, Dictionary<string, PackageItem> typeMap, Dictionary<string, PackageItem> dllByAsm)
        {
            PackageItem lastPayloadOwner = null;
            foreach (var e in dr.Events)
            {
                PackageItem it = null;
                var c = e.Caller ?? "";
                if (e.Kind == "ENTRY" || e.Kind == "TIMEOUT")
                {
                    var en = e.Entry ?? "";
                    if (en.StartsWith("delegate ")) { en = en.Substring(9); int dot = en.LastIndexOf('.'); if (dot > 0) en = en.Substring(0, dot) + "::" + en.Substring(dot + 1); }
                    c = "|" + en;
                }
                int bar = c.IndexOf('|');
                var asm = bar > 0 ? c.Substring(0, bar) : "";
                var member = bar >= 0 ? c.Substring(bar + 1) : c;
                if (asm.Length > 0 && dllByAsm.ContainsKey(asm)) it = dllByAsm[asm];
                if (it == null)
                {
                    var type = member.Split(new[] { "::" }, StringSplitOptions.None)[0].Split('+')[0];
                    var simple = type.Substring(type.LastIndexOf('.') + 1);
                    int tick = simple.IndexOf('`');
                    if (tick > 0) simple = simple.Substring(0, tick);
                    if (typeMap.ContainsKey(simple) && (asm.Length == 0 || asm == "Haetae.Package")) it = typeMap[simple];
                }
                if (it == null && asm.Length > 0 && asm != "Haetae.Package") it = lastPayloadOwner; // code from a hidden DLL
                e.Item = it;
                if (e.Kind == "PAYLOAD" && it != null) lastPayloadOwner = it;
            }
        }

        sealed class RunRule
        {
            public string Id; public Severity Sev; public Category Cat; public string Title; public Regex Api;
            public RunRule(string id, Severity s, Category c, string title, string api)
            { Id = id; Sev = s; Cat = c; Title = title; Api = new Regex(api, RegexOptions.Compiled); }
        }

        const Severity I = Severity.Info, L = Severity.Low, M = Severity.Medium, H = Severity.High;

        static readonly RunRule[] RunRules =
        {
            new RunRule("run.process", H, Category.Process, "실행해 보니 다른 프로그램을 실행하려 함", @"^System\.Diagnostics\.Process(::|$)"),
            new RunRule("run.registry", H, Category.Process, "실행해 보니 레지스트리에 접근하려 함", @"^Microsoft\.Win32\."),
            new RunRule("run.native", H, Category.Native, "실행해 보니 네이티브 함수를 직접 부르려 함", @"^pinvoke:|^System\.Runtime\.InteropServices\.(Marshal|NativeLibrary)::"),
            new RunRule("run.compile", H, Category.DynamicCode, "실행해 보니 새 코드를 만들어 실행하려 함", @"^System\.Reflection\.Emit\.|^Microsoft\.CSharp\.CSharpCodeProvider|^System\.CodeDom\.Compiler\."),
            new RunRule("run.loadfile", H, Category.DynamicCode, "실행해 보니 디스크의 다른 DLL을 불러오려 함", @"^System\.Reflection\.Assembly::(LoadFrom|LoadFile|UnsafeLoadFrom|LoadWithPartialName)$|^System\.AppDomain::"),
            new RunRule("run.dpapi", H, Category.Credential, "실행해 보니 Windows에 저장된 암호를 풀려 함", @"^System\.Security\.Cryptography\.ProtectedData::"),
            new RunRule("run.clipboard", H, Category.Credential, "실행해 보니 클립보드에 접근하려 함", @"Clipboard::"),
            new RunRule("run.network", M, Category.Network, "실행해 보니 인터넷에 접속하려 함", @"^System\.Net\.|^UnityEngine\.Networking\.|^UnityEngine\.WWW(::|$)|^BestHTTP\."),
            new RunRule("run.fingerprint", L, Category.Credential, "실행해 보니 사용자·PC 이름을 읽음", @"^System\.Environment::get_(UserName|MachineName|UserDomainName)$"),
            new RunRule("run.folder", L, Category.FileSystem, "실행해 보니 사용자 폴더·환경 변수를 찾음", @"^System\.Environment::(GetFolderPath|GetEnvironmentVariables?|ExpandEnvironmentVariables|GetLogicalDrives|get_CommandLine)$"),
            new RunRule("run.delete", M, Category.FileSystem, "실행해 보니 파일·폴더를 지우려 함", @"^System\.IO\.(File|Directory|FileInfo|DirectoryInfo)::(Delete|Move|Replace)$"),
            new RunRule("run.write", M, Category.FileSystem, "실행해 보니 파일을 쓰려 함", @"^System\.IO\.(File::(Write|Append|Create|Copy|Open|SetAttributes)\w*|Directory::CreateDirectory|FileStream::\.ctor|StreamWriter::\.ctor|BinaryWriter::\.ctor|FileInfo::(Create|Open|CopyTo)\w*)$"),
            new RunRule("run.read", L, Category.FileSystem, "실행해 보니 파일을 읽으려 함", @"^System\.IO\.(File::(Read|Exists)\w*|Directory::(Get|Enumerate|Exists)\w*|StreamReader::\.ctor|DirectoryInfo::\w+|DriveInfo::\w+)$"),
            new RunRule("run.exit", M, Category.Process, "실행해 보니 에디터를 끄려 함", @"^System\.Environment::(Exit|FailFast)$|^UnityEditor\.EditorApplication::Exit$|^UnityEngine\.Application::Quit$"),
            new RunRule("run.open", M, Category.Process, "실행해 보니 다른 앱으로 파일을 열려 함", @"^UnityEditor\.EditorUtility::(OpenWithDefaultApp|RevealInFinder)$"),
            new RunRule("run.openurl", L, Category.Network, "실행해 보니 웹 페이지를 열려 함", @"^UnityEngine\.Application::OpenURL$"),
            new RunRule("run.pkgman", M, Category.Overwrite, "실행해 보니 다른 패키지를 설치·삭제하려 함", @"^UnityEditor\.PackageManager\."),
            new RunRule("run.assets", L, Category.Overwrite, "실행해 보니 프로젝트 파일을 옮기거나 지우려 함", @"^UnityEditor\.(AssetDatabase::(DeleteAsset|MoveAsset|MoveAssetToTrash|ImportPackage|CopyAsset)|FileUtil::\w+)$"),
            new RunRule("run.defines", L, Category.Overwrite, "실행해 보니 프로젝트 설정을 바꾸려 함", @"^UnityEditor\.PlayerSettings::Set"),
            new RunRule("run.menu", L, Category.Other, "실행해 보니 다른 메뉴를 대신 누르려 함", @"^UnityEditor\.EditorApplication::(ExecuteMenuItem|OpenProject)$"),
        };

        static readonly Regex RegSystem = Rules.Strings.First(r => r.Id == "str.regsystem").Pattern;
        static readonly Regex StartupDir = Rules.Strings.First(r => r.Id == "str.startup").Pattern;

        static readonly Regex Absolute =new Regex(@"^([A-Za-z]:[\\/]|\\\\|/)", RegexOptions.Compiled);

        static void ToFindings(DynamicReport dr, ScanReport report)
        {
            var perItem = new Dictionary<PackageItem, Dictionary<string, List<string>>>();
            var meta = new Dictionary<string, RunRule>();
            foreach (var r in RunRules) meta[r.Id] = r;

            Action<PackageItem, string, string> add = (it, id, detail) =>
            {
                var key = it ?? Orphan;
                Dictionary<string, List<string>> d;
                if (!perItem.TryGetValue(key, out d)) perItem[key] = d = new Dictionary<string, List<string>>();
                List<string> l;
                if (!d.TryGetValue(id, out l)) d[id] = l = new List<string>();
                if (!string.IsNullOrEmpty(detail) && !l.Contains(detail)) l.Add(detail);
            };

            foreach (var e in dr.Events)
            {
                if (e.Kind == "PAYLOAD") { add(e.Item, "run.payload", e.ArgText); continue; }
                if (e.Kind == "TIMEOUT") { add(e.Item, "run.timeout", e.Phase + " · " + e.Entry); continue; }
                if (e.Kind != "CALL" || e.Mode != "emulated") continue;
                var api = e.Api.StartsWith("reflect:") ? e.Api.Substring(8) : e.Api;
                foreach (var r in RunRules)
                {
                    if (!r.Api.IsMatch(api)) continue;
                    var id = r.Id;
                    // Reading/writing a path inside the project is ordinary behaviour.
                    if ((id == "run.write" || id == "run.read") && !e.Args.Any(a => Absolute.IsMatch(a) && !a.Contains("/sandbox/Project") && !a.Contains(@"\sandbox\Project"))) id = "run.write" == id ? "run.write.local" : "run.read.local";
                    // A package deleting its own files: installers do it, but erasing itself after running is also a classic malware trick, so it stays Medium.
                    if (id == "run.delete" && e.Args.All(a => OwnPath(report, a))) id = "run.delete.self";
                    // Startup, policy and antivirus-exclusion keys are what malware uses to stay on the PC.
                    if (id == "run.registry" && e.Args.Any(a => RegSystem.IsMatch(a ?? ""))) id = "run.registry.system";
                    if (id == "run.write" && e.Args.Any(a => StartupDir.IsMatch(a ?? ""))) id = "run.write.startup";
                    add(e.Item, id, Describe(api, e));
                    break;
                }
            }

            if (dr.Tampered > 0)
                AddFinding(report, null, "run.tamper", H, Category.Obfuscation, Loc.T("실행해 보니 검사 기록을 속이거나 검사기를 건드리려 함"),
                    Loc.T("패키지 코드가 검사 도구 내부에 손대거나 가짜 기록을 내보냈습니다(") + dr.Tampered + Loc.T("건). 검사를 피하려는 코드일 가능성이 큽니다. 이 경우 실행 기록은 믿을 수 없습니다."));

            foreach (var kv in perItem)
            {
                var it = kv.Key == Orphan ? null : kv.Key;
                var ids = kv.Value;
                var allArgs = string.Join("\n", ids.Values.SelectMany(v => v));
                bool secret = Rules.Strings.Any(r => r.Severity >= Severity.Medium && r.Category == Category.Credential && r.Pattern.IsMatch(allArgs));
                bool net = ids.ContainsKey("run.network");
                bool gathers = ids.ContainsKey("run.fingerprint") || ids.ContainsKey("run.folder") || ids.ContainsKey("run.read") || ids.ContainsKey("run.dpapi") || ids.ContainsKey("run.clipboard");
                foreach (var id in ids.Keys.ToList())
                {
                    Severity sev; Category cat; string title;
                    RunRule r;
                    if (meta.TryGetValue(id, out r)) { sev = r.Sev; cat = r.Cat; title = Loc.T(r.Title); }
                    else if (id == "run.payload") { sev = H; cat = Category.DynamicCode; title = Loc.T("실행해 보니 숨겨진 DLL을 메모리에서 바로 불러옴"); }
                    else if (id == "run.timeout") { sev = L; cat = Category.Other; title = Loc.T("실행해 보니 끝나지 않음"); }
                    else if (id == "run.write.local") { sev = I; cat = Category.FileSystem; title = Loc.T("실행해 보니 프로젝트 안에 파일을 씀"); }
                    else if (id == "run.read.local") { sev = I; cat = Category.FileSystem; title = Loc.T("실행해 보니 프로젝트 안의 파일을 읽음"); }
                    else if (id == "run.write.startup") { sev = H; cat = Category.Process; title = Loc.T("실행해 보니 Windows 시작 프로그램 폴더에 파일을 넣으려 함"); }
                    else if (id == "run.registry.system") { sev = H; cat = Category.Process; title = Loc.T("실행해 보니 PC 시작·보안 설정 레지스트리를 건드리려 함"); }
                    else if (id == "run.delete.self") { sev = M; cat = Category.FileSystem; title = Loc.T("실행해 보니 패키지 자신의 파일을 지우려 함"); }
                    else continue;
                    if (id == "run.network" && secret) sev = H;
                    var detail = string.Join("\n", ids[id].Take(4)) + (ids[id].Count > 4 ? Loc.T("\n외 ") + (ids[id].Count - 4) + Loc.T("건") : "");
                    AddFinding(report, it, id, sev, cat, title, detail);
                }
                if (net && (gathers || secret))
                    AddFinding(report, it, "run.exfil", H, Category.Credential, Loc.T("실행해 보니 내 PC 정보를 모은 뒤 인터넷으로 보내려 함"),
                        Loc.T("같은 파일에서 정보 수집과 인터넷 접속이 함께 일어났습니다. 실제로는 아무것도 보내지지 않았습니다."));
            }
        }

        static readonly PackageItem Orphan = new PackageItem { Path = "(package)" }; // used only as a dictionary key

        /// <summary>For the UI: how risky one event is, and a short label.</summary>
        public static bool Rate(DynEvent e, out Severity sev, out string title)
        {
            sev = Severity.Info; title = null;
            if (e.Kind == "PAYLOAD") { sev = Severity.High; title = Loc.T("숨겨진 DLL을 메모리에 올림"); return true; }
            if (e.Kind == "TAMPER") { sev = Severity.High; title = Loc.T("검사 도구 내부에 손대려 함"); return true; }
            if (e.Kind != "CALL" || e.Mode != "emulated") return false;
            var api = e.Api.StartsWith("reflect:") ? e.Api.Substring(8) : e.Api;
            foreach (var r in RunRules)
            {
                if (!r.Api.IsMatch(api)) continue;
                sev = r.Sev;
                title = Loc.T(r.Title).Replace(Loc.T("실행해 보니 "), "");
                var args = e.ArgText;
                if (Rules.Strings.Any(s => s.Severity >= Severity.Medium && s.Category == Category.Credential && s.Pattern.IsMatch(args))) sev = Severity.High;
                // Same escalations as the findings, so one line never looks milder than the finding it produced.
                if (r.Id == "run.registry" && RegSystem.IsMatch(args)) { sev = Severity.High; title = Loc.T("실행해 보니 PC 시작·보안 설정 레지스트리를 건드리려 함").Replace(Loc.T("실행해 보니 "), ""); }
                if (r.Id == "run.write" && StartupDir.IsMatch(args)) { sev = Severity.High; title = Loc.T("실행해 보니 Windows 시작 프로그램 폴더에 파일을 넣으려 함").Replace(Loc.T("실행해 보니 "), ""); }
                return true;
            }
            return false;
        }

        static void SortFindings(ScanReport report)
        {
            foreach (var it in report.Items)
            {
                if (!it.Findings.Any(f => f.RuleId.StartsWith("run."))) continue;
                var sorted = it.Findings.OrderByDescending(f => f.Severity).ToList();
                it.Findings.Clear();
                it.Findings.AddRange(sorted);
            }
        }

        static void AddFinding(ScanReport report, PackageItem it, string id, Severity sev, Category cat, string title, string detail)
        {
            var f = new Finding { RuleId = id, Severity = sev, Category = cat, Title = title, Detail = detail };
            if (it != null) { it.Findings.RemoveAll(x => x.RuleId == id); it.Findings.Add(f); }
            else { report.PackageFindings.RemoveAll(x => x.RuleId == id); report.PackageFindings.Add(f); }
        }

        static string Describe(string api, DynEvent e)
        {
            var args = e.Args.Where(a => a != "null" && a.Length > 0).Take(3).ToArray();
            var shortApi = api.Substring(api.LastIndexOf('.', api.IndexOf("::", StringComparison.Ordinal) < 0 ? api.Length - 1 : api.IndexOf("::", StringComparison.Ordinal)) + 1);
            return shortApi + (args.Length > 0 ? "  " + string.Join(", ", args) : "");
        }

        /// <summary>Strips findings from a previous run (so running again doesn't double them up).</summary>
        public static void ClearFindings(ScanReport report)
        {
            report.PackageFindings.RemoveAll(f => f.RuleId.StartsWith("run."));
            foreach (var it in report.Items) it.Findings.RemoveAll(f => f.RuleId.StartsWith("run."));
        }
    }
}
