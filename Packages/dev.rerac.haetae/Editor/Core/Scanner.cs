using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace Haetae
{
    public static class Scanner
    {
        public const string SelfPackage = "Packages/dev.rerac.haetae";
        /// <summary>The folder Haetae lived in before it got its own ID (copies from the repository may still be there).</summary>
        public const string OldSelfPackage = "Packages/com.haetae.editor";

        public static ScanReport ScanFile(string path)
        {
            var report = new ScanReport { PackagePath = path, PackageName = Path.GetFileName(path) };
            var sw = Stopwatch.StartNew();
            try
            {
                if (VpmReader.LooksLikeZip(path)) VpmReader.Read(path, report);
                else
                {
                    long total;
                    var odd = new List<string>();
                    using (var s = File.OpenRead(path))
                        report.Items.AddRange(UnityPackageReader.Read(s, () => File.OpenRead(path), out total, odd));
                    report.TotalBytes = total;
                    AddStructure(report, odd);
                }
                Analyze(report, 0);
            }
            catch (Exception e)
            {
                report.Error = e.Message;
                report.PackageFindings.Add(new Finding
                {
                    RuleId = "pkg.broken", Severity = Severity.High, Category = Category.Other,
                    Title = Loc.T("패키지를 끝까지 읽지 못했습니다"), Detail = e.Message + (report.IsVpm || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? Loc.T("\n손상되었거나 VPM 패키지가 아닌 zip일 수 있습니다.") : Loc.T("\n손상되었거나 .unitypackage가 아닌 파일일 수 있습니다.")),
                });
            }
            report.Seconds = sw.Elapsed.TotalSeconds;
            return report;
        }

        /// <summary>A VPM zip that is only in memory (downloaded by the repository check). Nothing is written to disk.</summary>
        public static ScanReport ScanZipBytes(byte[] zip, string name)
        {
            var report = new ScanReport { PackageName = name };
            var sw = Stopwatch.StartNew();
            try
            {
                VpmReader.Read(new MemoryStream(zip, false), report);
                Analyze(report, 0);
            }
            catch (Exception e)
            {
                report.Error = e.Message;
                report.PackageFindings.Add(new Finding
                {
                    RuleId = "pkg.broken", Severity = Severity.High, Category = Category.Other,
                    Title = Loc.T("패키지를 끝까지 읽지 못했습니다"), Detail = e.Message + Loc.T("\n손상되었거나 VPM 패키지가 아닌 zip일 수 있습니다."),
                });
            }
            report.Seconds = sw.Elapsed.TotalSeconds;
            return report;
        }

        /// <summary>Items read some other way (UnityPackageReader.FromFiles on what Unity's import window unpacked), checked like a package.</summary>
        public static ScanReport ScanItems(List<PackageItem> items, string name)
        {
            var report = new ScanReport { PackageName = name };
            var sw = Stopwatch.StartNew();
            report.Items.AddRange(items);
            foreach (var it in items) report.TotalBytes += it.Size;
            Analyze(report, 0);
            report.Seconds = sw.Elapsed.TotalSeconds;
            return report;
        }

        static ScanReport ScanBytes(byte[] bytes, string name, int depth)
        {
            var report = new ScanReport { PackageName = name };
            long total;
            var odd = new List<string>();
            report.Items.AddRange(UnityPackageReader.Read(new MemoryStream(bytes), () => new MemoryStream(bytes), out total, odd));
            AddStructure(report, odd);
            Analyze(report, depth);
            return report;
        }

        /// <summary>tar 구조 속임수: 검사기와 Unity가 서로 다른 파일을 볼 수 있다. 읽을 수 있는 내용은 모두 검사했다.</summary>
        static void AddStructure(ScanReport report, List<string> odd)
        {
            if (odd.Count == 0) return;
            var lines = new List<string>();
            foreach (var o in odd) if (lines.Count < 8) lines.Add("· " + o);
            if (odd.Count > 8) lines.Add(Loc.T("· 외 ") + (odd.Count - 8) + Loc.T("개"));
            report.PackageFindings.Add(new Finding
            {
                RuleId = "pkg.structure", Severity = Severity.High, Category = Category.Obfuscation,
                Title = Loc.T("패키지 구조 속임수"),
                Detail = Loc.T("Unity가 만드는 .unitypackage에는 없는 구조입니다. 압축을 푸는 도구마다 다른 파일을 꺼낼 수 있어 검사를 피하는 데 쓰입니다. 읽을 수 있는 내용은 모두 검사했습니다. Haetae로 가져오면 검사한 내용만 담은 사본을 가져옵니다.\n")
                         + string.Join("\n", lines.ToArray()),
            });
        }

        static void Analyze(ScanReport report, int depth)
        {
            var items = report.Items;
            if (items.Count == 0)
                report.PackageFindings.Add(new Finding
                {
                    RuleId = "pkg.empty", Severity = Severity.Medium, Category = Category.Other,
                    Title = Loc.T("비어 있는 패키지"), Detail = Loc.T("가져올 파일이 하나도 없습니다. 확장자만 .unitypackage인 다른 파일일 수 있습니다."),
                });

            foreach (var it in items)
            {
                Classify(it);
                CheckPath(it, report.IsVpm);
                switch (it.Kind)
                {
                    case ItemKind.Script:
                        ScriptAnalyzer.Analyze(it);
                        break;
                    case ItemKind.ManagedDll:
                    case ItemKind.NativeBinary:
                        if (it.Content != null && it.Content.Length >= 2 && it.Content[0] == 'M' && it.Content[1] == 'Z')
                            DllAnalyzer.Analyze(it, DllAnalyzer.Parse(it.Content));
                        else if (it.Kind == ItemKind.NativeBinary)
                            Report.Add(it, "bin.native", Severity.High, Category.Native, Loc.T("네이티브 플러그인"),
                                Loc.T("기계어로 된 라이브러리(") + it.Extension + Loc.T(")입니다. 이 도구로는 안을 검사할 수 없습니다."), 0, null);
                        else
                            Report.Add(it, "dll.notpe", Severity.Medium, Category.Executable, Loc.T("DLL이 아닌 .dll 파일"),
                                Loc.T("확장자는 .dll이지만 내용은 다른 형식입니다."), 0, null);
                        if (it.Meta != null && Regex.IsMatch(it.Meta, @"isPreloaded:\s*1"))
                            Report.Add(it, "dll.preload", Severity.Low, Category.AutoRun, Loc.T("에디터 시작 시 미리 로드"),
                                Loc.T("플러그인 설정에서 '미리 로드'가 켜져 있어 Unity가 켜지자마자 불러옵니다."), 0, null);
                        it.RunsInEditor = true;
                        break;
                    case ItemKind.Executable:
                        Report.Add(it, "file.exe", Severity.High, Category.Executable, Loc.T("실행 파일"),
                            it.Extension + Loc.T(" 파일은 Unity가 쓰지 않습니다. 스크립트가 이 파일을 실행하도록 만들었을 수 있습니다."), 0, null);
                        break;
                    case ItemKind.CompilerConfig:
                        CheckRsp(it);
                        break;
                    case ItemKind.AssemblyDef:
                        CheckAsmdef(it, items);
                        break;
                    case ItemKind.NestedPackage:
                        CheckNested(it, depth);
                        break;
                    case ItemKind.Asset:
                        CheckDisguise(it);
                        break;
                }
                Combine(it);
            }
            CombineAcross(items);

            if (depth == 0)
            {
                int scripts = 0, dlls = 0;
                foreach (var it in items) { if (it.Kind == ItemKind.Script) scripts++; if (it.Kind == ItemKind.ManagedDll || it.Kind == ItemKind.NativeBinary) dlls++; }
                if (scripts + dlls > 0)
                    report.PackageFindings.Add(new Finding
                    {
                        RuleId = "pkg.code", Severity = Severity.Info, Category = Category.Other,
                        Title = Loc.T("실행되는 코드 포함"),
                        Detail = Loc.T("스크립트 ") + scripts + Loc.T("개, 라이브러리 ") + dlls + Loc.T("개가 들어 있습니다. 가져오면 Unity 에디터 안에서 내 계정 권한으로 실행될 수 있습니다."),
                    });
            }
        }

        static string Firstline(string s)
        {
            int nl = s.IndexOf('\n');
            s = (nl < 0 ? s : s.Substring(0, nl)).Trim();
            return s.Length > 120 ? s.Substring(0, 117) + "..." : s;
        }

        static void Classify(PackageItem it)
        {
            var ext = it.Extension;
            if (!it.HasAsset) { it.Kind = ItemKind.Folder; return; }
            switch (ext)
            {
                case ".cs": case ".js": case ".boo": it.Kind = ItemKind.Script; return;
                case ".dll": case ".winmd": it.Kind = ItemKind.ManagedDll; return;
                case ".asmdef": case ".asmref": it.Kind = ItemKind.AssemblyDef; return;
                case ".rsp": it.Kind = ItemKind.CompilerConfig; return;
                case ".unitypackage": it.Kind = ItemKind.NestedPackage; return;
            }
            if (Rules.ExecutableExtensions.Contains(ext)) { it.Kind = ItemKind.Executable; return; }
            if (Rules.NativeExtensions.Contains(ext)) { it.Kind = ItemKind.NativeBinary; return; }
            it.Kind = ItemKind.Asset;
        }

        static void CheckPath(PackageItem it, bool vpm)
        {
            var p = it.Path;
            if (p.Length == 0)
            {
                Report.Add(it, "path.missing", Severity.Medium, Category.Other, Loc.T("경로 정보 없음"), Loc.T("이 항목은 어디에 놓일지 알 수 없습니다. GUID: ") + it.Guid, 0, null);
                return;
            }
            if (p.Contains("..") || p.StartsWith("/") || p.Contains(":") || p.Contains("\\") || p.StartsWith("~"))
            {
                Report.Add(it, "path.escape", Severity.High, Category.Overwrite, Loc.T("프로젝트 밖으로 나가는 경로"),
                    "'" + p + Loc.T("' — 프로젝트 폴더 밖에 파일을 쓰려는 경로 형식입니다."), 0, null);
                return;
            }
            bool up;
            if (UnityPackageReader.WindowsPath(p, out up) != p)
                Report.Add(it, "path.disguise", Severity.High, Category.Obfuscation, Loc.T("모양을 바꿔 적은 경로"),
                    "'" + p + Loc.T("' — 이름 끝의 점·공백이나 빈 폴더 이름이 들어 있습니다. Windows는 이것을 지우고 다른 이름으로 만들기 때문에, 검사기에 보이는 파일 종류와 실제로 생기는 파일이 다를 수 있습니다."), 0, null);
            if (p.StartsWith("ProjectSettings/"))
                Report.Add(it, "path.settings", Severity.Medium, Category.Overwrite, Loc.T("프로젝트 설정 변경"),
                    Loc.T("가져오면 프로젝트 설정(") + it.FileName + Loc.T(")이 이 패키지의 것으로 바뀝니다."), 0, null);
            else if (!p.StartsWith("Assets/") && p != "Assets" && !p.StartsWith("Packages/"))
                Report.Add(it, "path.odd", Severity.Medium, Category.Overwrite, Loc.T("일반적이지 않은 위치"),
                    "'" + p + Loc.T("' — Assets나 Packages 밖입니다."), 0, null);

            // VPM zip은 파일 전체가 Packages/<이름>에 놓인다. 이름이 공식 패키지면 패키지 단위(vpm.officialname)로 한 번만 알린다.
            if (vpm) { }
            else if (p.StartsWith(SelfPackage, StringComparison.OrdinalIgnoreCase) || p.StartsWith(OldSelfPackage, StringComparison.OrdinalIgnoreCase) || p.IndexOf("/Haetae/", StringComparison.OrdinalIgnoreCase) >= 0)
                Report.Add(it, "path.self", Severity.High, Category.Overwrite, Loc.T("검사 도구 자체를 바꾸려 함"),
                    Loc.T("이 검사 도구의 파일을 덮어쓰거나 끼워 넣으려 합니다."), 0, null);
            else if (it.HasAsset && (p.StartsWith("Packages/com.vrchat", StringComparison.OrdinalIgnoreCase) || p.StartsWith("Assets/VRCSDK", StringComparison.OrdinalIgnoreCase)
                     || p.StartsWith("Assets/Udon/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("Packages/com.unity.", StringComparison.OrdinalIgnoreCase)))
                Report.Add(it, "path.sdk", Severity.High, Category.Overwrite, Loc.T("VRChat SDK·Unity 패키지 파일 덮어쓰기"),
                    Loc.T("SDK나 Unity 공식 패키지 안에 파일을 넣거나 바꿉니다. VRChat SDK는 로그인과 업로드를 맡고 있어서, 바뀌면 계정 정보가 새어 나갈 수 있습니다. 정상적인 기믹 패키지는 보통 그러지 않습니다."), 0, null);

        }

        /// <summary>
        /// 현재 프로젝트와 비교하는 검사(GUID 충돌, 덮어쓰기). Unity API를 쓰므로 메인 스레드에서 부른다.
        /// </summary>
        public static void ApplyProject(ScanReport report, IProjectContext project)
        {
            foreach (var it in report.Items)
            {
                if (!it.HasAsset || it.Path.Length == 0) continue;
                CheckAgainstProject(it, project);
                it.Findings.Sort((a, b) => b.Severity != a.Severity ? b.Severity.CompareTo(a.Severity) : a.Line.CompareTo(b.Line));
            }
            if (report.IsVpm) VpmManifest.ApplyProject(report, project);
        }

        static void CheckAgainstProject(PackageItem it, IProjectContext project)
        {
            var p = it.Path;
            var existing = project.PathForGuid(it.Guid);
            if (!string.IsNullOrEmpty(existing) && !string.Equals(existing, p, StringComparison.OrdinalIgnoreCase))
                Report.Add(it, "guid.clash", existing.StartsWith("Packages/com.vrchat") || existing.StartsWith("Assets/VRCSDK") ? Severity.High : Severity.Medium,
                    Category.Overwrite, Loc.T("다른 파일과 같은 ID (GUID 충돌)"),
                    Loc.T("프로젝트의 '") + existing + Loc.T("'와 같은 GUID입니다. 가져오면 그 파일이 이것으로 바뀌거나 옮겨질 수 있습니다."), 0, null);
            else if (!string.IsNullOrEmpty(existing) || project.FileExists(p))
                Report.Add(it, "file.update", Severity.Info, Category.Overwrite, Loc.T("기존 파일 덮어쓰기"), Loc.T("프로젝트에 이미 있는 파일을 이 패키지의 것으로 바꿉니다."), 0, null);

            // .asmref가 GUID로 가리키는 어셈블리가 프로젝트의 SDK·Unity·Haetae 것인지
            if (it.Extension == ".asmref" && it.Content != null)
            {
                var target = JsonString(ScriptAnalyzer.Decode(it.Content), "reference") ?? "";
                if (target.StartsWith("GUID:", StringComparison.OrdinalIgnoreCase))
                {
                    var at = project.PathForGuid(target.Substring(5).Trim().ToLowerInvariant());
                    if (!string.IsNullOrEmpty(at) && (at.StartsWith("Packages/com.vrchat", StringComparison.OrdinalIgnoreCase) || at.StartsWith("Packages/com.unity.", StringComparison.OrdinalIgnoreCase)
                        || at.StartsWith("Assets/VRCSDK", StringComparison.OrdinalIgnoreCase) || at.StartsWith("Assets/Udon/", StringComparison.OrdinalIgnoreCase)
                        || at.StartsWith(SelfPackage, StringComparison.OrdinalIgnoreCase) || at.IndexOf("/Haetae/", StringComparison.OrdinalIgnoreCase) >= 0))
                        Report.Add(it, "asm.inject", Severity.High, Category.Overwrite, Loc.T("공식 어셈블리에 코드 끼워 넣기"),
                            Loc.T("이 폴더의 스크립트를 '") + at + Loc.T("' 어셈블리에 넣어 컴파일합니다. VRChat SDK·Unity·Haetae 내부에 그대로 접근할 수 있습니다."), 0, null);
                }
            }
        }

        static readonly Regex StdRef = new Regex(@"^[-/](r|reference):""?(System(\.[\w.]+)?|Microsoft\.[\w.]+|mscorlib|netstandard)(\.dll)?""?$", RegexOptions.IgnoreCase);

        /// <summary>csc.rsp 줄마다 무엇을 바꾸는지 본다. 표준 라이브러리 참조만 있으면 낮게, 그 밖은 높게.</summary>
        static void CheckRsp(PackageItem it)
        {
            var text = it.Content != null ? ScriptAnalyzer.Decode(it.Content) : "";
            var risky = new List<string>();
            var other = new List<string>();
            var defines = new List<string>();
            bool onlyStd = true;
            // Assets/csc.rsp는 프로젝트 전체에, 폴더 안의 rsp는 그 폴더의 어셈블리에만 적용된다.
            bool global = string.Equals(it.Path, "Assets/csc.rsp", StringComparison.OrdinalIgnoreCase) || string.Equals(it.Path, "Assets/mcs.rsp", StringComparison.OrdinalIgnoreCase);
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                if (StdRef.IsMatch(line)) continue;
                var l = line.ToLowerInvariant();
                if (l.StartsWith("-define") || l.StartsWith("/define") || l.StartsWith("-d:") || l.StartsWith("/d:")) { defines.Add(line); continue; }
                onlyStd = false;
                if (l.StartsWith("-r:") || l.StartsWith("/r:") || l.StartsWith("-reference:") || l.StartsWith("/reference:")
                    || l.StartsWith("-unsafe") || l.StartsWith("/unsafe") || l.StartsWith("-analyzer") || l.StartsWith("-a:")
                    || l.StartsWith("@"))
                    risky.Add(line);
                else other.Add(line);
            }
            if (onlyStd && defines.Count > 0)
                Report.Add(it, "file.rsp", global ? Severity.Medium : Severity.Low, Category.Overwrite, Loc.T("컴파일러 설정 (.rsp): 정의 기호"),
                    (global ? Loc.T("프로젝트 전체 스크립트에 정의 기호를 추가해, 다른 패키지의 #if 분기까지 바꿀 수 있습니다:\n") : Loc.T("이 패키지 어셈블리에만 정의 기호를 추가합니다:\n"))
                    + string.Join("\n", defines.ToArray()), 0, defines[0]);
            else if (onlyStd)
                Report.Add(it, "file.rsp", Severity.Low, Category.Overwrite, Loc.T("컴파일러 설정 (.rsp): 표준 라이브러리 참조"),
                    Loc.T(".NET 기본 라이브러리를 참조하도록 컴파일 설정을 바꿉니다. 흔히 쓰는 설정입니다."), 0, Firstline(text));
            else if (risky.Count > 0)
                Report.Add(it, "file.rsp", Severity.High, Category.Overwrite, Loc.T("컴파일러 설정 파일 (.rsp)"),
                    Loc.T("컴파일 방식을 바꿔 다른 DLL을 끌어오거나 unsafe·정의 기호·분석기를 켭니다:\n") + string.Join("\n", risky.ToArray()), 0, risky[0]);
            else
                Report.Add(it, "file.rsp", Severity.Medium, Category.Overwrite, Loc.T("컴파일러 설정 파일 (.rsp)"),
                    Loc.T("컴파일 옵션을 바꿉니다:\n") + string.Join("\n", other.ToArray()), 0, other[0]);
        }

        /// <summary>VRChat SDK·Unity·.NET·Haetae, 그리고 Unity가 미리 정해 둔 어셈블리 이름. 패키지가 이 이름을 쓰면 원래 어셈블리를 대신하거나 그 안에 섞인다.</summary>
        internal static bool ProtectedAssembly(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            var n = name.Trim();
            foreach (var p in new[] { "VRC.", "VRCSDK", "VRCCore", "UnityEngine", "UnityEditor", "Unity.", "Haetae", "Assembly-CSharp", "Assembly-UnityScript", "Assembly-Boo" })
                if (n.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var x in new[] { "mscorlib", "netstandard", "System", "System.Core" })
                if (string.Equals(n, x, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static string JsonString(string json, string key)
        {
            var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            return m.Success ? Regex.Unescape(m.Groups[1].Value) : null;
        }

        static string AsmdefName(PackageItem it) { return it.Content != null ? JsonString(ScriptAnalyzer.Decode(it.Content), "name") : null; }

        /// <summary>
        /// .asmref는 이 폴더의 스크립트를 다른 어셈블리에 넣는다. SDK 어셈블리에 넣으면 SDK 내부(로그인·업로드)에 그대로 접근한다.
        /// 같은 패키지의 asmdef를 가리키면 정상. GUID로 가리키는데 패키지 안에 없으면 프로젝트와 비교할 때(ApplyProject) 다시 본다.
        /// </summary>
        static void CheckAsmref(PackageItem it, List<PackageItem> items)
        {
            var json = it.Content != null ? ScriptAnalyzer.Decode(it.Content) : "";
            var target = JsonString(json, "reference") ?? "";
            var name = ResolveAsmref(target, items);
            if (name != null && Own(name, items)) return;
            if (ProtectedAssembly(name ?? target))
                Report.Add(it, "asm.inject", Severity.High, Category.Overwrite, Loc.T("공식 어셈블리에 코드 끼워 넣기"),
                    Loc.T("이 폴더의 스크립트를 '") + (name ?? target) + Loc.T("' 어셈블리에 넣어 컴파일합니다. VRChat SDK·Unity·Haetae 내부에 그대로 접근할 수 있습니다."), 0, null);
            else if (!target.StartsWith("GUID:", StringComparison.OrdinalIgnoreCase))
                Report.Add(it, "asm.join", Severity.Medium, Category.Overwrite, Loc.T("다른 패키지의 어셈블리에 코드 넣기"),
                    Loc.T("이 폴더의 스크립트를 '") + target + Loc.T("' 어셈블리에 넣어 컴파일합니다. 그 패키지 내부에 접근할 수 있습니다."), 0, null);
            else
                Report.Add(it, "asm.join", Severity.Medium, Category.Overwrite, Loc.T("다른 패키지의 어셈블리에 코드 넣기"),
                    Loc.T("이 폴더의 스크립트를 패키지 밖의 어셈블리(") + target + Loc.T(")에 넣어 컴파일합니다. 그 어셈블리 내부에 접근할 수 있습니다."), 0, null);
        }

        static string ResolveAsmref(string target, List<PackageItem> items)
        {
            if (!target.StartsWith("GUID:", StringComparison.OrdinalIgnoreCase)) return target.Length > 0 ? target : null;
            var g = target.Substring(5).Trim().ToLowerInvariant();
            foreach (var x in items)
                if (x.Guid == g && x.Extension == ".asmdef") return AsmdefName(x);
            return null;
        }

        static bool Own(string name, List<PackageItem> items)
        {
            foreach (var x in items)
                if (x.Extension == ".asmdef" && string.Equals(AsmdefName(x), name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static void CheckAsmdef(PackageItem it, List<PackageItem> items)
        {
            if (it.Extension == ".asmref") { CheckAsmref(it, items); return; }
            var json = it.Content != null ? ScriptAnalyzer.Decode(it.Content) : "";
            var asmName = JsonString(json, "name");
            if (ProtectedAssembly(asmName))
                Report.Add(it, "asm.name", Severity.High, Category.Overwrite, Loc.T("공식 어셈블리 이름 사용"),
                    Loc.T("어셈블리 이름이 '") + asmName + Loc.T("'입니다. VRChat SDK·Unity·Haetae가 쓰는 이름이라, 원래 어셈블리를 대신하거나 그것과 충돌합니다."), 0, null);
            if (Regex.IsMatch(json, "\"allowUnsafeCode\"\\s*:\\s*true"))
                Report.Add(it, "asm.unsafe", Severity.Low, Category.Native, Loc.T("unsafe 코드 허용"), Loc.T("이 어셈블리는 포인터를 쓰는 코드를 컴파일할 수 있습니다."), 0, null);
            if (Regex.IsMatch(json, "\"overrideReferences\"\\s*:\\s*true"))
            {
                var m = Regex.Match(json, "\"precompiledReferences\"\\s*:\\s*\\[([^\\]]*)\\]");
                var refs = m.Success ? m.Groups[1].Value.Replace("\"", "").Replace("\n", "").Replace("\r", "").Trim() : "";
                if (refs.Length > 0)
                    Report.Add(it, "asm.refs", Severity.Info, Category.Other, Loc.T("DLL 직접 참조"), refs, 0, null);
            }
        }

        static void CheckNested(PackageItem it, int depth)
        {
            if (depth >= 2 || it.Content == null || !it.ContentComplete)
            {
                Report.Add(it, "nested.unscanned", Severity.Medium, Category.Other, Loc.T("패키지 안의 패키지 (검사 안 함)"),
                    Loc.T("너무 크거나 너무 깊어 안을 검사하지 않았습니다. 따로 열어 검사하세요."), 0, null);
                return;
            }
            ScanReport inner;
            try { inner = ScanBytes(it.Content, it.FileName, depth + 1); }
            catch (Exception e)
            {
                Report.Add(it, "nested.broken", Severity.Medium, Category.Other, Loc.T("패키지 안의 패키지를 읽지 못함"), e.Message, 0, null);
                return;
            }
            var worst = inner.Overall;
            var lines = new List<string>();
            foreach (var f in inner.PackageFindings)
                if (f.Severity >= Severity.Medium && lines.Count < 8) lines.Add("· " + f.Title);
            foreach (var sub in inner.Items)
                foreach (var f in sub.Findings)
                    if (f.Severity >= Severity.Medium && lines.Count < 8) lines.Add("· " + sub.FileName + ": " + f.Title);
            Report.Add(it, "nested", worst >= Severity.Medium ? worst : Severity.Low, Category.Other,
                Loc.T("패키지 안의 패키지 (") + inner.Items.Count + Loc.T("개 항목)"),
                Loc.T("이 파일은 지금 가져오지 않지만, 나중에 열면 아래 항목이 들어옵니다.\n") + (lines.Count > 0 ? string.Join("\n", lines.ToArray()) : Loc.T("· 눈에 띄는 위험 신호 없음")), 0, null);
        }

        static void CheckDisguise(PackageItem it)
        {
            var c = it.Content;
            if (c == null || c.Length < 4) return;
            string kind = null;
            if (c[0] == 'M' && c[1] == 'Z') kind = Loc.T("Windows 실행 파일(EXE/DLL)");
            else if (c[0] == 0x7F && c[1] == 'E' && c[2] == 'L' && c[3] == 'F') kind = Loc.T("Linux 실행 파일(ELF)");
            else if ((c[0] == 0xCF || c[0] == 0xCE) && c[1] == 0xFA && c[2] == 0xED && c[3] == 0xFE) kind = Loc.T("macOS 실행 파일");
            if (kind == null) return;
            it.Kind = ItemKind.Executable;
            Report.Add(it, "file.disguised", Severity.High, Category.Executable, Loc.T("다른 파일로 위장한 실행 파일"),
                Loc.T("확장자는 ") + (it.Extension.Length > 0 ? it.Extension : Loc.T("(없음)")) + Loc.T("인데 내용은 ") + kind + Loc.T("입니다. 정상 패키지에서는 볼 일이 없습니다."), 0, null);
            if (c[0] == 'M') DllAnalyzer.Analyze(it, DllAnalyzer.Parse(c));
        }

        // 조합의 재료. 다른 조합 결과(combo.*)는 재료로 치지 않는다.
        delegate bool Part(PackageItem it);
        static bool Got(PackageItem it, Category c, Severity atLeast)
        {
            foreach (var f in it.Findings) if (f.Category == c && f.Severity >= atLeast && !f.RuleId.StartsWith("combo.")) return true;
            return false;
        }
        static bool HasRule(PackageItem it, params string[] ids)
        {
            foreach (var f in it.Findings) if (Array.IndexOf(ids, f.RuleId) >= 0) return true;
            return false;
        }
        static readonly Part Net = i => Got(i, Category.Network, Severity.Medium);
        static readonly Part Proc = i => Got(i, Category.Process, Severity.High);
        static readonly Part Native = i => Got(i, Category.Native, Severity.High);
        static readonly Part Dyn = i => Got(i, Category.DynamicCode, Severity.High);
        static readonly Part Cred = i => Got(i, Category.Credential, Severity.Medium);
        static readonly Part Files = i => Got(i, Category.FileSystem, Severity.Medium);
        static readonly Part Auto = i => Got(i, Category.AutoRun, Severity.Low);
        static readonly Part Obf = i => Got(i, Category.Obfuscation, Severity.Low);
        static readonly Part Finger = i => HasRule(i, "proc.fingerprint", "api.fingerprint");
        static readonly Part ApiName = i => HasRule(i, "str.apiname");
        static readonly Part Reflect = i => HasRule(i, "dyn.reflection", "dyn.gettype", "api.reflection", "api.gettype");

        static bool Any(List<PackageItem> g, Part p) { foreach (var i in g) if (p(i)) return true; return false; }

        sealed class ComboHit { public string Id, Title, Detail; public Severity Sev; public Category Cat; public Part[] From; }

        /// <summary>
        /// 위험한 조합. files가 null이면 한 파일 안, 아니면 같은 어셈블리의 여러 파일(files는 그 이름들)을 함께 본 결과.
        /// </summary>
        static List<ComboHit> Combos(List<PackageItem> g, string files)
        {
            var hits = new List<ComboHit>();
            var parts = new List<string>();
            var from = new List<Part> { Auto };
            if (Any(g, Net)) { parts.Add(Loc.T("인터넷 통신")); from.Add(Net); }
            if (Any(g, Proc)) { parts.Add(Loc.T("프로그램 실행")); from.Add(Proc); }
            if (Any(g, Native)) { parts.Add(Loc.T("Windows API 호출")); from.Add(Native); }
            if (Any(g, Dyn)) { parts.Add(Loc.T("숨은 코드 실행")); from.Add(Dyn); }
            if (Any(g, Cred)) { parts.Add(Loc.T("로그인 정보 접근")); from.Add(Cred); }
            if (Any(g, Files)) { parts.Add(Loc.T("개인 폴더 접근")); from.Add(Files); }
            string list = string.Join(Loc.Current == Lang.Japanese ? "、" : ", ", parts.ToArray());

            // 인터넷 통신만 있는 자동 실행은 업데이트 확인 도구에서 흔하므로 '주의'에 머문다.
            bool onlyNetwork = parts.Count == 1 && parts[0] == Loc.T("인터넷 통신");
            if (Any(g, Auto) && parts.Count > 0)
                hits.Add(new ComboHit
                {
                    Id = "combo.autorun", Sev = onlyNetwork ? Severity.Medium : Severity.High, Cat = Category.AutoRun, From = from.ToArray(),
                    Title = onlyNetwork ? Loc.T("가져오자마자 인터넷에 접속할 수 있음") : Loc.T("가져오자마자 ") + parts[parts.Count > 1 && parts[0] == Loc.T("인터넷 통신") ? 1 : 0] + Loc.T("까지 할 수 있는 구조"),
                    Detail = (files == null
                                 ? Loc.T("자동 실행 표시와 ") + list + Loc.T(" 기능이 한 파일에 함께 있습니다. 따로 누르지 않아도 가져오는 순간 실행됩니다.")
                                 : Loc.T("자동 실행 표시와 ") + list + Loc.T(" 기능이 같은 어셈블리의 여러 파일(") + files + Loc.T(")에 나뉘어 있습니다. 서로 불러 쓰면 따로 누르지 않아도 가져오는 순간 실행됩니다."))
                             + (onlyNetwork ? Loc.T(" 업데이트 확인용인 경우가 많으니 접속 주소를 확인하세요.") : ""),
                });

            if (Any(g, Obf) && Any(g, Dyn))
                hits.Add(new ComboHit
                {
                    Id = "combo.hidden", Sev = Severity.High, Cat = Category.Obfuscation, From = new[] { Obf, Dyn }, Title = Loc.T("숨긴 코드를 풀어서 실행"),
                    Detail = files == null
                        ? Loc.T("감춰 둔 데이터를 해독하는 코드와 코드를 불러와 실행하는 기능이 함께 있습니다. 전형적인 악성 코드 로더 형태입니다.")
                        : Loc.T("감춰 둔 데이터를 해독하는 코드와 코드를 불러와 실행하는 기능이 같은 어셈블리의 여러 파일(") + files + Loc.T(")에 나뉘어 있습니다. 전형적인 악성 코드 로더 형태입니다."),
                });

            if (Any(g, Net) && (Any(g, Cred) || Any(g, Finger)))
                hits.Add(new ComboHit
                {
                    Id = "combo.exfil", Sev = Severity.High, Cat = Category.Credential, From = new[] { Net, Cred, Finger }, Title = Loc.T("개인 정보를 밖으로 보낼 수 있는 구조"),
                    Detail = files == null
                        ? Loc.T("로그인·PC 정보를 읽는 코드와 인터넷 통신 코드가 함께 있습니다.")
                        : Loc.T("로그인·PC 정보를 읽는 코드와 인터넷 통신 코드가 같은 어셈블리의 여러 파일(") + files + Loc.T(")에 나뉘어 있습니다."),
                });

            // typeof·Type.GetType + GetMethod("Start")처럼 위험한 기능을 이름(문자열)으로 찾아 부르는 경우
            if (Any(g, ApiName) && Any(g, Reflect))
                hits.Add(new ComboHit
                {
                    Id = "dyn.hiddencall", Sev = Severity.High, Cat = Category.DynamicCode, From = new[] { ApiName, Reflect }, Title = Loc.T("위험한 기능을 이름으로 찾아 부름"),
                    Detail = files == null
                        ? Loc.T("리플렉션으로 프로그램 실행·코드 불러오기 같은 기능을 이름(문자열)으로 찾아 부릅니다. 코드에 직접 쓰지 않아 검사를 피하려는 방식입니다.")
                        : Loc.T("위험한 기능의 이름과 리플렉션 호출이 같은 어셈블리의 여러 파일(") + files + Loc.T(")에 나뉘어 있습니다. 코드에 직접 쓰지 않아 검사를 피하려는 방식입니다."),
                });
            return hits;
        }

        /// <summary>한 파일 안에서 위험한 조합을 찾아 한 단계 높인다.</summary>
        static void Combine(PackageItem it)
        {
            if (it.Findings.Count == 0) return;
            foreach (var h in Combos(new List<PackageItem> { it }, null))
                Report.Add(it, h.Id, h.Sev, h.Cat, h.Title, h.Detail, 0, null);
            SortFindings(it);
        }

        static void SortFindings(PackageItem it)
        {
            it.Findings.Sort((a, b) => b.Severity != a.Severity ? b.Severity.CompareTo(a.Severity) : a.Line.CompareTo(b.Line));
        }

        /// <summary>
        /// 같은 어셈블리로 컴파일되는 스크립트를 묶어 조합을 한 번 더 본다. 자동 실행(A.cs)과 로더(B.cs)를 나눠도 잡힌다.
        /// 묶음: 가장 가까운 상위 폴더의 asmdef, asmdef가 없으면 Assembly-CSharp(-Editor) 전체 하나.
        /// (에디터 어셈블리는 런타임 어셈블리를 불러 쓸 수 있으므로 둘을 나누지 않는다)
        /// 한 파일에서 이미 나온 조합은 다시 붙이지 않는다. 등급은 한 파일에서 나올 때와 같다.
        /// </summary>
        static void CombineAcross(List<PackageItem> items)
        {
            // 폴더 → 어셈블리 이름. asmref 폴더는 가리키는 어셈블리와 한 묶음이다.
            var dirs = new List<KeyValuePair<string, string>>();
            foreach (var it in items)
            {
                if (it.Kind != ItemKind.AssemblyDef) continue;
                int s = it.Path.LastIndexOf('/');
                var dir = s < 0 ? "" : it.Path.Substring(0, s + 1);
                string asm = null;
                if (it.Extension == ".asmref")
                {
                    var target = it.Content != null ? JsonString(ScriptAnalyzer.Decode(it.Content), "reference") ?? "" : "";
                    asm = ResolveAsmref(target, items) ?? target;
                }
                else asm = AsmdefName(it);
                dirs.Add(new KeyValuePair<string, string>(dir, "asm:" + (asm ?? dir).ToLowerInvariant()));
            }
            var groups = new Dictionary<string, List<PackageItem>>();
            foreach (var it in items)
            {
                if (it.Kind != ItemKind.Script) continue;
                string best = null, key = "";
                foreach (var d in dirs)
                    if (it.Path.StartsWith(d.Key, StringComparison.OrdinalIgnoreCase) && (best == null || d.Key.Length >= best.Length)) { best = d.Key; key = d.Value; }
                if (!groups.ContainsKey(key)) groups[key] = new List<PackageItem>();
                groups[key].Add(it);
            }
            foreach (var g in groups.Values)
            {
                if (g.Count < 2) continue;
                foreach (var h in Combos(g, "?"))
                {
                    bool already = false;
                    foreach (var it in g) if (HasRule(it, h.Id)) { already = true; break; }
                    if (already) continue;
                    var users = new List<PackageItem>();
                    foreach (var it in g)
                        foreach (var p in h.From) if (p(it)) { users.Add(it); break; }
                    if (users.Count < 2) continue;
                    var names = new List<string>();
                    foreach (var u in users) names.Add(u.FileName);
                    var named = Combos(users, string.Join(", ", names.ToArray())).Find(x => x.Id == h.Id);
                    if (named == null) continue;
                    foreach (var u in users) { Report.Add(u, named.Id, named.Sev, named.Cat, named.Title, named.Detail, 0, null); SortFindings(u); }
                }
            }
        }
    }
}
