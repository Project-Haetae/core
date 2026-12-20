// Unity batchmode smoke test. Copied into tests/UnityProject/Assets/Editor/Smoke by tests/unity.ps1.
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Haetae.Tests
{
    [InitializeOnLoad]
    public static class HaetaeSmoke
    {
        // 가져온 스크립트가 컴파일되면 도메인이 다시 로드되므로, 검증은 리로드 뒤에 이어서 한다.
        static HaetaeSmoke()
        {
            if (!SessionState.GetBool("Haetae.Smoke.Pending", false)) return;
            SessionState.SetBool("Haetae.Smoke.Pending", false);
            outDir = Path.GetFullPath(Path.Combine(Application.dataPath, "../../out"));
            log.AddRange(SessionState.GetString("Haetae.Smoke.Log", "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries));
            foreach (var l in log) if (l.StartsWith("FAIL")) failures++;
            EditorApplication.delayCall += () => Done("after reload");
        }

        static string outDir;
        static readonly List<string> log = new List<string>();
        static int failures;
        static double deadline;

        /// <summary>For looking at the window by hand: opens it on a test package (Unity started with -executeMethod Haetae.Tests.HaetaeSmoke.OpenForLook).</summary>
        public static void OpenForLook()
        {
            var pkg = Environment.GetEnvironmentVariable("HAETAE_SHOW") ?? Path.GetFullPath(Path.Combine(Application.dataPath, "../../out/evil.unitypackage"));
            EditorApplication.delayCall += () => UI.HaetaeWindow.Open(pkg);
        }

        /// <summary>For looking by hand: Unity's own import window on a package (HAETAE_SHOW), as a double-click would open it.</summary>
        public static void OpenUnityImportForLook()
        {
            var pkg = Environment.GetEnvironmentVariable("HAETAE_SHOW");
            if (string.IsNullOrEmpty(pkg)) return;
            EditorApplication.delayCall += () => AssetDatabase.ImportPackage(pkg, true);
        }

        /// <summary>For looking at the window by hand: the VCC repository check on this PC (reads only).</summary>
        public static void OpenVccForLook()
        {
            EditorApplication.delayCall += () => UI.HaetaeWindow.OpenVccAudit();
        }

        public static void Run()
        {
            outDir = Path.GetFullPath(Path.Combine(Application.dataPath, "../../out"));
            try
            {
                var evil = Scanner.ScanFile(Path.Combine(outDir, "evil.unitypackage"));
                Scanner.ApplyProject(evil, new Ctx());
                Check(evil.Overall == Severity.High, "evil overall High: " + evil.Overall);

                var before = Loc.Current;
                Loc.Current = Lang.Japanese;
                var ja = Scanner.ScanFile(Path.Combine(outDir, "evil.unitypackage"));
                bool jaOk = false;
                foreach (var it in ja.Items) foreach (var f in it.Findings) if (f.RuleId == "proc.start" && f.Title == "別のプログラムの実行") jaOk = true;
                Loc.Current = before;
                Check(jaOk, "Japanese findings in Unity");

                var upd = Scanner.ScanFile(Path.Combine(outDir, "updater.unitypackage"));
                Scanner.ApplyProject(upd, new Ctx());
                Check(upd.Overall == Severity.Medium, "updater overall Medium: " + upd.Overall);

                // VPM zip: package.json checks, and legacyFolders GUIDs resolved in this project.
                var vEvil = Scanner.ScanFile(Path.Combine(outDir, "vpm-evil.zip"));
                Scanner.ApplyProject(vEvil, new Ctx());
                Check(vEvil.IsVpm && vEvil.Overall == Severity.High && HasRule(vEvil, "vpm.officialname"), "vpm-evil High with official name: " + vEvil.Overall);
                var vGood = Scanner.ScanFile(Path.Combine(outDir, "vpm-good.zip"));
                Scanner.ApplyProject(vGood, new Ctx());
                Check(vGood.VpmName == "com.example.goodtool", "vpm-good name: " + vGood.VpmName);
                // unity.ps1 placed a folder with GoodTool's legacy GUID at Assets/SmokeMoved/GoodTool
                Severity here = Severity.Info; bool hereFound = false;
                foreach (var f in vGood.PackageFindings) if (f.RuleId == "vpm.legacy.here") { hereFound = true; here = f.Severity; }
                Check(hereFound && here == Severity.High, "vpm legacy GUID resolved to moved folder: " + (hereFound ? here.ToString() : "none"));

                // VCC repository check on the fake VCC folder tests/run.ps1 made (its record file is the one run.ps1 left).
                var vcc = VccAudit.Run(Path.Combine(outDir, "vcc-fake"), Path.Combine(outDir, "vcc-unity-seen.tsv"));
                Check(vcc.Vcc != null && vcc.Overall == Severity.High && HasRule(vcc, "vcc.shadow") && HasRule(vcc, "vcc.officialname"), "vcc check in Unity: " + vcc.Overall + " " + vcc.Error);

                // "받아서 검사" in Mono: the cached zip read in memory, a hash mismatch, and refused addresses (no connection is made).
                var goodPkg = new VccPackage { Name = "com.example.goodtool", Version = "1.0.0", Sha = new string('0', 64), Zip = "https://127.0.0.1:1/none.zip" };
                var fo = new FetchOptions { VccFolder = Path.Combine(outDir, "vcc-fake") };
                var got = VpmFetch.Get(goodPkg, fo, null);
                var fr = VpmFetch.Check(goodPkg, got);
                Check(got.Cached && fr.IsVpm && HasRule(fr, "vcc.fetch.sha") && fr.Overall == Severity.High, "fetch from cache in Unity: cached=" + got.Cached + " " + fr.Overall);
                int refused = 0;
                foreach (var u in new[] { "http://example.com/a.zip", "https://127.0.0.1/a.zip", "https://192.168.0.1/a.zip", "https://[::ffff:10.0.0.1]/a.zip", "https://[fe80::1]/a.zip" })
                {
                    try { VpmFetch.Download(u, new FetchOptions(), null); }
                    catch (InvalidDataException) { refused++; }
                    catch (Exception) { }
                }
                Check(refused == 5, "fetch refuses internal/http addresses in Unity: " + refused + "/5");

                // Run-it check from inside Unity (Mono): the sandbox launcher, the Unity toolchain, and the package-path lookup.
                var drop = Scanner.ScanFile(Path.Combine(outDir, "dropper.unitypackage"));
                var pi = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(Scanner).Assembly);
                var dr = DynamicAnalyzer.Run(drop, new DynamicOptions
                {
                    UnityData = EditorApplication.applicationContentsPath,
                    RunnerSource = Path.Combine(pi.resolvedPath, "Runner~"),
                    CacheDir = Path.Combine(Path.GetTempPath(), "Haetae"),
                }, null);
                Check(dr.Error == null && dr.Finished && dr.Contained, "dynamic run in Unity: error=" + dr.Error + " finished=" + dr.Finished);
                Check(dr.Payloads > 0, "dynamic found hidden DLL");
                bool sawProcess = false;
                foreach (var it in drop.Items) foreach (var f in it.Findings) if (f.RuleId == "run.process" && f.Detail.Contains("powershell")) sawProcess = true;
                Check(sawProcess, "dynamic saw powershell launch");

                // Unity's own import window: the files Unity unpacks for it, checked as ImportWatch does (the window itself needs a GUI).
                var asm = typeof(EditorWindow).Assembly;
                var util = asm.GetType("UnityEditor.PackageUtility");
                var extract = util.GetMethod("ExtractAndPrepareAssetList", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                var args = new object[] { Path.Combine(outDir, "evil.unitypackage"), null, null };
                var unityItems = extract.Invoke(null, args) as Array;
                var watch = typeof(UI.HaetaeWindow).Assembly.GetType("Haetae.UI.ImportWatch");
                var scanUnity = watch.GetMethod("ScanUnityItems", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                var fromWindow = scanUnity.Invoke(null, new object[] { unityItems, "evil" }) as ScanReport;
                int code = 0; foreach (var it in fromWindow.Items) if (it.Kind == ItemKind.Script && it.ContentComplete) code++;
                Check(unityItems != null && unityItems.Length > 0 && fromWindow.Overall == Severity.High && HasRule(fromWindow, "proc.start") && code > 0,
                    "Unity import window's files checked: " + (unityItems == null ? "no items" : unityItems.Length + " items, " + code + " scripts, " + fromWindow.Overall));
                var pkgPaths = new HashSet<string>();
                foreach (var it in evil.Items) if (it.HasAsset) pkgPaths.Add(it.Path);
                int same = 0;
                foreach (var it in fromWindow.Items) if (pkgPaths.Contains(it.Path)) same++;
                Check(same == pkgPaths.Count && fromWindow.Items.Count == pkgPaths.Count, "same files as the package scan: " + same + " / " + fromWindow.Items.Count + " / " + pkgPaths.Count);

                var excluded = new HashSet<string>();
                foreach (var it in upd.Items) if (it.FileName == "UpdateChecker.cs") excluded.Add(it.Guid);
                Check(excluded.Count == 1, "found UpdateChecker guid");
                var filtered = Path.Combine(outDir, "updater-filtered.unitypackage");
                PackageFilter.Write(Path.Combine(outDir, "updater.unitypackage"), filtered, excluded);

                SessionState.SetBool("Haetae.Smoke.Pending", true);
                SessionState.SetString("Haetae.Smoke.Log", string.Join("\n", log.ToArray()));
                AssetDatabase.importPackageFailed += (n, e) => { Check(false, "import failed: " + e); Finish(); };
                deadline = EditorApplication.timeSinceStartup + 120;
                EditorApplication.update += Watchdog;
                AssetDatabase.ImportPackage(filtered, false);
                AssetDatabase.Refresh();
                if (File.Exists("Assets/CoolGimmick/Scripts/Spinner.cs")) { SessionState.SetBool("Haetae.Smoke.Pending", false); Done("sync"); }
            }
            catch (Exception e)
            {
                Check(false, "exception: " + e);
                Finish();
            }
        }

        /// <summary>GUI 모드에서 창을 띄워 눈으로 확인할 때 쓴다.</summary>
        [MenuItem("Tools/Project Haetae/(테스트) 악성 샘플 열기")]
        public static void Show()
        {
            var dir = Path.GetFullPath(Path.Combine(Application.dataPath, "../../out"));
            Haetae.UI.HaetaeWindow.Open(Path.Combine(dir, "evil.unitypackage"));
        }

        static void Watchdog()
        {
            if (EditorApplication.timeSinceStartup > deadline) { Check(false, "import timed out"); Finish(); }
        }

        static void Done(string name)
        {
            AssetDatabase.Refresh();
            Check(File.Exists("Assets/CoolGimmick/Scripts/Spinner.cs"), "Spinner.cs imported");
            Check(!File.Exists("Assets/CoolGimmick/Editor/UpdateChecker.cs"), "UpdateChecker.cs excluded");
            Finish();
        }

        static void Check(bool ok, string what)
        {
            log.Add((ok ? "PASS " : "FAIL ") + what);
            if (!ok) failures++;
        }

        static void Finish()
        {
            EditorApplication.update -= Watchdog;
            SessionState.SetBool("Haetae.Smoke.Pending", false);
            log.Add(failures == 0 ? "UNITY ALL PASS" : failures + " UNITY FAILURE(S)");
            File.WriteAllLines(Path.Combine(outDir, "unity-smoke.txt"), log.ToArray());
            EditorApplication.Exit(failures == 0 ? 0 : 1);
        }

        static int CountFiles(ScanReport r)
        {
            int n = 0;
            foreach (var it in r.Items) if (it.HasAsset) n++;
            return n;
        }

        static bool HasRule(ScanReport r, string id)
        {
            foreach (var f in r.PackageFindings) if (f.RuleId == id) return true;
            foreach (var it in r.Items) foreach (var f in it.Findings) if (f.RuleId == id) return true;
            return false;
        }

        sealed class Ctx : IProjectContext
        {
            public string PathForGuid(string guid) { var p = AssetDatabase.GUIDToAssetPath(guid); return string.IsNullOrEmpty(p) ? null : p; }
            public bool FileExists(string p) { return File.Exists(p); }
        }
    }
}
