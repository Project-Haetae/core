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
                    using (var s = File.OpenRead(path))
                        report.Items.AddRange(UnityPackageReader.Read(s, () => File.OpenRead(path), out total));
                    report.TotalBytes = total;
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

        static ScanReport ScanBytes(byte[] bytes, string name, int depth)
        {
            var report = new ScanReport { PackageName = name };
            long total;
            report.Items.AddRange(UnityPackageReader.Read(new MemoryStream(bytes), () => new MemoryStream(bytes), out total));
            Analyze(report, depth);
            return report;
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
                        CheckAsmdef(it);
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
                case ".asmdef": it.Kind = ItemKind.AssemblyDef; return;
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

        static void CheckAsmdef(PackageItem it)
        {
            var json = it.Content != null ? ScriptAnalyzer.Decode(it.Content) : "";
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

        /// <summary>한 파일 안에서 위험한 조합을 찾아 한 단계 높인다.</summary>
        static void Combine(PackageItem it)
        {
            if (it.Findings.Count == 0) return;
            var parts = new List<string>();
            if (it.Has(Category.Network, Severity.Medium)) parts.Add(Loc.T("인터넷 통신"));
            if (it.Has(Category.Process, Severity.High)) parts.Add(Loc.T("프로그램 실행"));
            if (it.Has(Category.Native, Severity.High)) parts.Add(Loc.T("Windows API 호출"));
            if (it.Has(Category.DynamicCode, Severity.High)) parts.Add(Loc.T("숨은 코드 실행"));
            if (it.Has(Category.Credential, Severity.Medium)) parts.Add(Loc.T("로그인 정보 접근"));
            if (it.Has(Category.FileSystem, Severity.Medium)) parts.Add(Loc.T("개인 폴더 접근"));

            // 인터넷 통신만 있는 자동 실행은 업데이트 확인 도구에서 흔하므로 '주의'에 머문다.
            bool onlyNetwork = parts.Count == 1 && parts[0] == Loc.T("인터넷 통신");
            if (it.Has(Category.AutoRun, Severity.Low) && parts.Count > 0)
                Report.Add(it, "combo.autorun", onlyNetwork ? Severity.Medium : Severity.High, Category.AutoRun,
                    onlyNetwork ? Loc.T("가져오자마자 인터넷에 접속할 수 있음") : Loc.T("가져오자마자 ") + parts[parts.Count > 1 && parts[0] == Loc.T("인터넷 통신") ? 1 : 0] + Loc.T("까지 할 수 있는 구조"),
                    Loc.T("자동 실행 표시와 ") + string.Join(Loc.Current == Lang.Japanese ? "、" : ", ", parts.ToArray()) + Loc.T(" 기능이 한 파일에 함께 있습니다. 따로 누르지 않아도 가져오는 순간 실행됩니다.")
                    + (onlyNetwork ? Loc.T(" 업데이트 확인용인 경우가 많으니 접속 주소를 확인하세요.") : ""), 0, null);

            if (it.Has(Category.Obfuscation, Severity.Low) && it.Has(Category.DynamicCode, Severity.High))
                Report.Add(it, "combo.hidden", Severity.High, Category.Obfuscation, Loc.T("숨긴 코드를 풀어서 실행"),
                    Loc.T("감춰 둔 데이터를 해독하는 코드와 코드를 불러와 실행하는 기능이 함께 있습니다. 전형적인 악성 코드 로더 형태입니다."), 0, null);

            if (it.Has(Category.Network, Severity.Medium) && (it.Has(Category.Credential, Severity.Medium) || it.Has(Category.Process, Severity.Low) && it.Findings.Exists(f => f.RuleId == "proc.fingerprint")))
                Report.Add(it, "combo.exfil", Severity.High, Category.Credential, Loc.T("개인 정보를 밖으로 보낼 수 있는 구조"),
                    Loc.T("로그인·PC 정보를 읽는 코드와 인터넷 통신 코드가 함께 있습니다."), 0, null);

            it.Findings.Sort((a, b) => b.Severity != a.Severity ? b.Severity.CompareTo(a.Severity) : a.Line.CompareTo(b.Line));
        }
    }
}
