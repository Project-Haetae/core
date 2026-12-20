using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Haetae;

static class Program
{
    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length >= 2 && args[0] == "scan")
        {
            var r = Scanner.ScanFile(args[1]);
            Print(r);
            return (int)r.Overall;
        }
        if (args.Length >= 1 && args[0] == "vcc")
        {
            // haetae vcc [vcc-folder] [--seen <file>] [--remember]
            string folder = VccAudit.DefaultFolder(), seen = VccAudit.DefaultSeenFile();
            bool remember = false;
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--seen" && i + 1 < args.Length) seen = args[++i];
                else if (args[i] == "--remember") remember = true;
                else folder = args[i];
            }
            var r = VccAudit.Run(folder, seen);
            var v = r.Vcc;
            Console.WriteLine($"-- vcc: repos={v.Repos.Count} packages={v.Packages} versions={v.Versions} nosha={v.NoSha} seen={(v.SeenAt.HasValue ? v.SeenAt.Value.ToString("s") : "none")}");
            Print(r);
            if (remember) { VccAudit.Remember(r, seen); Console.WriteLine("remembered " + v.Rows.Count + " versions"); }
            return (int)r.Overall;
        }
        if (args.Length >= 2 && args[0] == "fetch")
        {
            // haetae fetch <zip-url> [--name n] [--version v] [--sha hex] [--vcc folder] [--max-bytes n] [--test-loopback-http]
            var p = new VccPackage { Zip = args[1], Name = "com.test.fetch", Version = "1.0.0", Sha = "" };
            var o = new FetchOptions();
            for (int i = 2; i < args.Length; i++)
            {
                if (args[i] == "--name" && i + 1 < args.Length) p.Name = args[++i];
                else if (args[i] == "--version" && i + 1 < args.Length) p.Version = args[++i];
                else if (args[i] == "--sha" && i + 1 < args.Length) p.Sha = args[++i];
                else if (args[i] == "--vcc" && i + 1 < args.Length) o.VccFolder = args[++i];
                else if (args[i] == "--max-bytes" && i + 1 < args.Length) o.MaxBytes = long.Parse(args[++i]);
                else if (args[i] == "--test-loopback-http") o.LoopbackHttpForTests = true;
            }
            VpmFetch.Got g;
            try { g = VpmFetch.Get(p, o, s => Console.Error.WriteLine("... " + s)); }
            catch (Exception e) { Console.WriteLine("FETCH REFUSED: " + e.Message); return 70; }
            Console.WriteLine($"-- fetch: bytes={g.Zip.Length} cached={g.Cached}");
            var r = VpmFetch.Check(p, g);
            Print(r);
            return (int)r.Overall;
        }
        if (args.Length >= 2 && args[0] == "logo")
        {
            // Writes the logo SVGs used by the README (same shapes the editor window draws).
            Directory.CreateDirectory(args[1]);
            foreach (var (name, color) in new[] { ("logo", "#1d2a3a"), ("logo-dark", "#e6edf3") })
                File.WriteAllText(Path.Combine(args[1], name + ".svg"), Logo.Svg(color, true, true));
            File.WriteAllText(Path.Combine(args[1], "figure.svg"), Logo.Svg("#1d2a3a", true, false));
            return 0;
        }
        if (args.Length >= 1 && args[0] == "rule-pairs")
        {
            // Every script rule needs a DLL-side twin (or an explicit null with a reason in Rules.CodeToApi).
            var api = new HashSet<string> { "dll.pinvoke" };
            foreach (var r in Rules.Api) api.Add(r.Id);
            int bad = 0;
            foreach (var r in Rules.Code)
            {
                if (!Rules.CodeToApi.TryGetValue(r.Id, out var twin)) { Console.WriteLine("no entry in CodeToApi: " + r.Id); bad++; }
                else if (twin != null && !api.Contains(twin)) { Console.WriteLine("twin missing: " + r.Id + " -> " + twin); bad++; }
            }
            foreach (var k in Rules.CodeToApi.Keys)
                if (Array.Find(Rules.Code, r => r.Id == k) == null) { Console.WriteLine("stale CodeToApi entry: " + k); bad++; }
            Console.WriteLine(bad == 0 ? "rule pairs ok (" + Rules.Code.Length + ")" : bad + " problem(s)");
            return bad == 0 ? 0 : 1;
        }
        if (args.Length >= 2 && args[0] == "loc-check")
        {
            // Every Korean string in the source needs a Japanese translation (menu attributes are already bilingual).
            var rx = new System.Text.RegularExpressions.Regex("(?<![@\\w\"])\"((?:[^\"\\\\\\r\\n]|\\\\.)*[가-힣](?:[^\"\\\\\\r\\n]|\\\\.)*)\"");
            int missing = 0, total = 0;
            foreach (var f in Directory.GetFiles(args[1], "*.cs", SearchOption.AllDirectories))
            {
                if (f.EndsWith("Loc.Ja.cs")) continue;
                var lines = File.ReadAllLines(f);
                for (int i = 0; i < lines.Length; i++)
                {
                    var l = lines[i];
                    if (l.TrimStart().StartsWith("//") || l.Contains("[MenuItem(") || System.Text.RegularExpressions.Regex.IsMatch(l, @"const string \w*Menu\w* = ")) continue;   // menu names carry both languages
                    foreach (System.Text.RegularExpressions.Match m in rx.Matches(l))
                    {
                        total++;
                        var key = System.Text.RegularExpressions.Regex.Unescape(m.Groups[1].Value.Replace("\\\"", "\""));
                        if (!Loc.Has(key)) { missing++; Console.WriteLine($"missing ja: {Path.GetFileName(f)}:{i + 1}  {m.Groups[1].Value}"); }
                    }
                }
            }
            Console.WriteLine($"loc-check: {total} strings, {missing} missing");
            return missing == 0 ? 0 : 1;
        }
        if (args.Length >= 2 && args[0] == "safedelete-test")
        {
            // A work folder holding a junction that points at a "canary" folder: after deleting, the canary must still be there.
            var root = Path.GetFullPath(args[1]);
            var canary = Path.Combine(root, "canary");
            var work = Path.Combine(root, "work");
            Directory.CreateDirectory(canary); File.WriteAllText(Path.Combine(canary, "keep.txt"), "keep");
            Directory.CreateDirectory(Path.Combine(work, "sub"));
            File.WriteAllText(Path.Combine(work, "sub", "x.txt"), "x");
            var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(work, "sub", "link")}\" \"{canary}\"") { UseShellExecute = false, RedirectStandardOutput = true });
            mk.WaitForExit();
            DynamicAnalyzer.SafeDelete(work);
            bool ok = !Directory.Exists(work) && File.Exists(Path.Combine(canary, "keep.txt"));
            Console.WriteLine(ok ? "safedelete ok" : "safedelete FAILED");
            return ok ? 0 : 1;
        }
        if (args.Length >= 3 && args[0] == "sbtest")
        {
            // Sandbox self-check: haetae sbtest <contain 0|1> <exe> [args...]
            var dir = Path.Combine(Path.GetTempPath(), "Haetae", "sbtest");
            Directory.CreateDirectory(dir);
            var env = new Dictionary<string, string> { { "SystemRoot", Environment.GetEnvironmentVariable("SystemRoot") }, { "TEMP", dir }, { "TMP", dir } };
            foreach (var k in (Environment.GetEnvironmentVariable("HAETAE_ENV") ?? "").Split(new[]{','}, StringSplitOptions.RemoveEmptyEntries)) env[k] = Environment.GetEnvironmentVariable(k) ?? dir;
            var res = Sandbox.Run(args[2], string.Join(" ", args, 3, args.Length - 3), dir, env, null, new[] { dir }, args[1] == "1", 20000, 1L << 30, Console.WriteLine);
            Console.WriteLine($"exit=0x{res.ExitCode:X8} timeout={res.TimedOut}");
            return 0;
        }
        if (args.Length >= 2 && args[0] == "run")
        {
            // haetae run <pkg> [--unity <Editor/Data>] [--nocontain] [--keep]
            var r = Scanner.ScanFile(args[1]);
            var o = new DynamicOptions
            {
                UnityData = @"C:\Program Files\Unity\Hub\Editor\2022.3.22f1\Editor\Data",
                RunnerSource = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Packages", "dev.rerac.haetae", "Runner~")),
                CacheDir = Path.Combine(Path.GetTempPath(), "Haetae"),
            };
            for (int i = 2; i < args.Length; i++)
            {
                if (args[i] == "--unity" && i + 1 < args.Length) o.UnityData = args[++i];
                else if (args[i] == "--runner" && i + 1 < args.Length) o.RunnerSource = args[++i];
                else if (args[i] == "--ref" && i + 1 < args.Length) o.ExtraRefs.Add(Path.GetFullPath(args[++i]));
                else if (args[i] == "--nocontain") o.Contain = false;
                else if (args[i] == "--keep") o.KeepWork = true;
            }
            var d = DynamicAnalyzer.Run(r, o, s => Console.Error.WriteLine("... " + s));
            Console.WriteLine($"-- dynamic: contained={d.Contained} finished={d.Finished} timeout={d.TimedOut} entries={d.Entries} rewritten={d.Rewritten} payloads={d.Payloads} {d.Seconds:0.0}s");
            if (d.Error != null) Console.WriteLine("   ERROR " + d.Error);
            foreach (var n in d.Notes) Console.WriteLine("   note " + n);
            foreach (var c in d.Compiled) Console.WriteLine("   compiled " + c);
            foreach (var kv in d.NotRun) Console.WriteLine("   notrun " + kv.Key + " : " + kv.Value);
            foreach (var e in d.Events)
                Console.WriteLine("   " + e.Kind + (e.Mode != null ? "/" + e.Mode : "") + "  " + (e.Kind == "ENTRY" ? e.Phase + "  " + e.Entry : e.Api + "  [" + e.ArgText.Replace("\n", " ") + "]  @" + e.Caller)
                                  + "  -> " + (e.Item?.Path ?? "-"));
            Print(r);
            return d.Error != null ? 70 : (int)r.Overall;
        }
        if (args.Length >= 3 && args[0] == "batch")
        {
            Batch(args[1], args[2]);
            return 0;
        }
        if (args.Length >= 3 && args[0] == "pack")
        {
            Pack(args[1], args[2]);
            Console.WriteLine("packed " + args[2]);
            return 0;
        }
        if (args.Length >= 3 && args[0] == "filter")
        {
            var excluded = new HashSet<string>();
            for (int i = 3; i < args.Length; i++) excluded.Add(args[i]);
            int kept = PackageFilter.Write(args[1], args[2], excluded);
            Console.WriteLine("kept " + kept);
            return 0;
        }
        Console.WriteLine("usage: haetae scan <file.unitypackage>\n       haetae pack <folder-with-Assets> <out.unitypackage>\n       haetae filter <src> <dst> <guid>...");
        return 64;
    }

    /// <summary>폴더 안의 모든 .unitypackage를 검사해 패키지별 한 줄 요약과 규칙별 집계를 남긴다. 상세 보고서는 outDir에.</summary>
    static void Batch(string dir, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var tally = new SortedDictionary<string, List<string>>();
        var lines = new List<string>();
        foreach (var file in Directory.GetFiles(dir, "*.unitypackage", SearchOption.AllDirectories))
        {
            var r = Scanner.ScanFile(file);
            var name = Path.GetRelativePath(dir, file);
            int scripts = r.CountKind(ItemKind.Script), dlls = r.CountKind(ItemKind.ManagedDll) + r.CountKind(ItemKind.NativeBinary);
            lines.Add($"{r.Overall,-6}\tH{r.CountItems(Severity.High)} M{r.CountItems(Severity.Medium)}\tcs{scripts} dll{dlls}\t{r.Seconds:0.00}s\t{name}");
            foreach (var it in r.Items)
                foreach (var f in it.Findings)
                    if (f.Severity >= Severity.Low)
                    {
                        var key = f.Severity + "\t" + f.RuleId;
                        if (!tally.TryGetValue(key, out var l)) tally[key] = l = new List<string>();
                        l.Add(name + " :: " + it.Path + (f.Line > 0 ? ":" + f.Line : "") + (string.IsNullOrEmpty(f.Snippet) ? "" : "  > " + f.Snippet));
                    }
            var sw = new StringWriter();
            var old = Console.Out; Console.SetOut(sw); Print(r); Console.SetOut(old);
            File.WriteAllText(Path.Combine(outDir, name.Replace('\\', '_').Replace('/', '_') + ".txt"), sw.ToString());
        }
        lines.Sort(string.CompareOrdinal);
        File.WriteAllLines(Path.Combine(outDir, "_summary.txt"), lines);
        var t = new List<string>();
        foreach (var kv in tally)
        {
            t.Add($"{kv.Key}\t{kv.Value.Count}");
            foreach (var x in kv.Value) t.Add("    " + x);
        }
        File.WriteAllLines(Path.Combine(outDir, "_rules.txt"), t);
        foreach (var l in lines) Console.WriteLine(l);
    }

    static void Print(ScanReport r)
    {
        Console.WriteLine("== " + r.PackageName + " : " + r.Overall + "  (" + r.Items.Count + " items, " + r.Seconds.ToString("0.000") + "s)");
        foreach (var f in r.PackageFindings) Console.WriteLine("  [pkg] {" + f.RuleId + "} " + f);
        foreach (var it in r.Items)
        {
            if (it.Findings.Count == 0) continue;
            Console.WriteLine("  " + it.Path + "  <" + it.Kind + (it.RunsInEditor ? ", editor" : "") + "> " + it.Guid);
            foreach (var f in it.Findings)
            {
                Console.WriteLine("      {" + f.RuleId + "} " + f.ToString().Replace("\n", "\n        "));
                if (!string.IsNullOrEmpty(f.Snippet)) Console.WriteLine("        > " + f.Snippet);
            }
        }
    }

    /// <summary>폴더(Assets/... 등)를 .unitypackage로 묶는다. 테스트 샘플 생성용.</summary>
    static void Pack(string root, string outFile)
    {
        root = Path.GetFullPath(root);
        using (var w = new TarWriter(outFile))
        {
            var dirs = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                for (int i = rel.IndexOf('/'); i > 0; i = rel.IndexOf('/', i + 1)) dirs.Add(rel.Substring(0, i));
                AddItem(w, rel, File.ReadAllBytes(file));
            }
            foreach (var d in dirs) AddItem(w, d, null);
        }
    }

    static void AddItem(TarWriter w, string rel, byte[] content)
    {
        // 경로 앞에 "@guid=..." 같은 꼼수 없이, 경로 해시로 GUID를 만든다. 'pathname-override' 파일로 경로를 바꿀 수 있게 한다.
        var path = rel;
        var guid = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(path))).ToLowerInvariant();
        var meta = "fileFormatVersion: 2\nguid: " + guid + "\n" + (content == null ? "folderAsset: yes\n" : "");
        if (rel.EndsWith(".dll")) meta += "PluginImporter:\n  isPreloaded: " + (rel.Contains("Preload") ? 1 : 0) + "\n";
        if (content != null && rel.Contains("__")) path = rel.Replace("__DOTDOT__", "..").Replace("__VRCSDK__", "Packages/com.vrchat.base").Replace("__BS__", "\\");
        if (path.Contains("Packages/com.vrchat.base")) path = path.Substring(path.IndexOf("Packages/"));
        w.Add(guid + "/", '5', null, 0);
        if (content != null) w.Add(guid + "/asset", '0', new MemoryStream(content), content.Length);
        var m = Encoding.UTF8.GetBytes(meta);
        w.Add(guid + "/asset.meta", '0', new MemoryStream(m), m.Length);
        var p = Encoding.UTF8.GetBytes(path + "\n00");
        w.Add(guid + "/pathname", '0', new MemoryStream(p), p.Length);
    }
}
