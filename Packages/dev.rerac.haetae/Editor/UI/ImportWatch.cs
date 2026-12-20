using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Haetae.UI
{
    /// <summary>
    /// Unity's own "Import Unity Package" window (a double-clicked file, Assets > Import Package > Custom Package):
    /// the files Unity has unpacked for it are checked as they are, before the import button is pressed.
    /// Nothing is changed in that window; a package with dangerous files brings up a dialog that can cancel the import.
    /// The window's fields are internal, so they are read by reflection; if a Unity version lacks them, this stays off.
    /// </summary>
    [InitializeOnLoad]
    static class ImportWatch
    {
        const string EnabledKey = "Haetae.WatchImportWindow";
        const string EnabledMenu = "Tools/Project Haetae/Unity 가져오기 창에서도 검사 ・ Unityのインポート画面でも検査";
        const string LastMenu = "Tools/Project Haetae/가져오기 창의 검사 결과 ・ インポート画面の検査結果";
        const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        static readonly Type WindowType, ItemType;
        static readonly FieldInfo ItemsField, NameField, FGuid, FExported, FSource, FFolder;
        static readonly MethodInfo CancelMethod;

        static int seen;                 // the import window already handled
        static double next;
        static Task<ScanReport> task;
        static EditorWindow taskWindow;
        static List<Src> taskSrc;
        static string taskName;
        static ScanReport last;          // the last result, for the menu while that window is open
        static EditorWindow lastWindow;
        static List<Src> lastSrc;
        static readonly HashSet<string> checkedNames = new HashSet<string>();

        sealed class Src { public string Guid, Path, Asset, Meta; }

        static ImportWatch()
        {
            try
            {
                var asm = typeof(EditorWindow).Assembly;
                WindowType = asm.GetType("UnityEditor.PackageImport");
                ItemType = asm.GetType("UnityEditor.ImportPackageItem");
                if (WindowType == null || ItemType == null) return;
                ItemsField = WindowType.GetField("m_ImportPackageItems", Inst);
                NameField = WindowType.GetField("m_PackageName", Inst);
                FGuid = ItemType.GetField("guid", Inst);
                FExported = ItemType.GetField("exportedAssetPath", Inst);
                FSource = ItemType.GetField("sourceFolder", Inst);
                FFolder = ItemType.GetField("isFolder", Inst);
                var util = asm.GetType("UnityEditor.PackageUtility");
                if (util != null)
                    CancelMethod = util.GetMethod("ImportPackageAssetsCancelledFromGUI", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        null, new[] { typeof(string), ItemType.MakeArrayType() }, null);
            }
            catch (Exception) { WindowType = null; }
            if (Supported) EditorApplication.update += Tick;
        }

        static bool Supported { get { return WindowType != null && ItemsField != null && FExported != null && FSource != null; } }
        static bool On { get { return EditorPrefs.GetBool(EnabledKey, true); } }

        /// <summary>This package was checked in Unity's window (so the "imported without a check" note is not needed).</summary>
        internal static bool Checked(string packageName) { return packageName != null && checkedNames.Contains(Key(packageName)); }
        static string Key(string name) { try { return Path.GetFileNameWithoutExtension(name); } catch (ArgumentException) { return name; } }

        [MenuItem(EnabledMenu, priority = 21)]
        static void Toggle() { EditorPrefs.SetBool(EnabledKey, !On); }
        [MenuItem(EnabledMenu, true)]
        static bool ToggleValidate() { Menu.SetChecked(EnabledMenu, Supported && On); return Supported; }

        [MenuItem(LastMenu, priority = 22)]
        static void ShowLast() { if (last != null && lastWindow != null) HaetaeWindow.OpenUnityImport(last, lastWindow, Rescan(lastSrc, last.PackageName)); }
        [MenuItem(LastMenu, true)]
        static bool ShowLastValidate() { return last != null && lastWindow != null; }

        static void Tick()
        {
            if (task != null) { if (task.IsCompleted) Finish(); return; }
            double now = EditorApplication.timeSinceStartup;
            if (now < next) return;
            next = now + 0.4;
            if (!On) return;
            var wins = Resources.FindObjectsOfTypeAll(WindowType);
            if (wins.Length == 0) { seen = 0; return; }
            var w = wins[0] as EditorWindow;
            if (w == null || w.GetInstanceID() == seen) return;
            seen = w.GetInstanceID();
            if (Entry.ImportingThroughChecker != null) return;   // opened by Haetae after its own check

            List<Src> src;
            string name;
            try { src = Read(w, out name); }
            catch (Exception e) { Debug.LogWarning(Loc.T("[Haetae] Unity 가져오기 창의 파일 목록을 읽지 못했습니다: ") + e.Message); return; }
            if (src == null) return;
            taskWindow = w; taskSrc = src; taskName = name;
            task = Task.Run(Rescan(src, name));
        }

        static List<Src> Read(EditorWindow w, out string name)
        {
            name = NameField != null ? NameField.GetValue(w) as string : null;
            if (string.IsNullOrEmpty(name)) name = "package";
            return ReadItems(ItemsField.GetValue(w) as Array);
        }

        /// <summary>For the smoke test: Unity's own unpacked item list (PackageUtility.ExtractAndPrepareAssetList), checked as the window's would be.</summary>
        static ScanReport ScanUnityItems(Array items, string name) { return Rescan(ReadItems(items) ?? new List<Src>(), name)(); }

        static List<Src> ReadItems(Array items)
        {
            if (items == null) return null;
            var list = new List<Src>();
            foreach (var o in items)
            {
                if (o == null) continue;
                if (FFolder != null && FFolder.GetValue(o) is bool folder && folder) continue;
                var source = FSource.GetValue(o) as string;
                var path = FExported.GetValue(o) as string;
                if (string.IsNullOrEmpty(source)) continue;
                list.Add(new Src
                {
                    Guid = FGuid != null ? FGuid.GetValue(o) as string : null,
                    Path = path,
                    Asset = Path.Combine(source, "asset"),
                    Meta = Path.Combine(source, "asset.meta"),
                });
            }
            return list;
        }

        /// <summary>Reads the unpacked files (off the main thread) and checks them.</summary>
        static Func<ScanReport> Rescan(List<Src> src, string name)
        {
            return () =>
            {
                var items = new List<PackageItem>();
                foreach (var s in src)
                {
                    try { items.Add(UnityPackageReader.FromFiles(s.Guid, s.Path, s.Asset, s.Meta)); }
                    catch (IOException) { }                       // Unity cleared its folder meanwhile
                    catch (UnauthorizedAccessException) { }
                }
                return Scanner.ScanItems(items, name);
            };
        }

        static void Finish()
        {
            var t = task; var w = taskWindow; var src = taskSrc; var name = taskName;
            task = null; taskWindow = null; taskSrc = null; taskName = null;
            if (t.IsFaulted)
            {
                Debug.LogWarning(Loc.T("[Haetae] Unity 가져오기 창의 패키지를 검사하지 못했습니다: ") + t.Exception.GetBaseException().Message);
                return;
            }
            var r = t.Result;
            try { Scanner.ApplyProject(r, new ProjectFiles()); } catch (Exception e) { Debug.LogException(e); }
            checkedNames.Add(Key(name));
            last = r; lastWindow = w; lastSrc = src;
            bool open = w != null;

            var risky = new List<string>();
            int high = 0, medium = 0;
            foreach (var f in r.PackageFindings) if (f.Severity == Severity.High) risky.Add("· " + f.Title);
            foreach (var i in r.Items)
            {
                if (i.MaxSeverity == Severity.High) { high++; if (risky.Count < 6) risky.Add("· " + i.FileName + " — " + i.Findings[0].Title); }
                else if (i.MaxSeverity == Severity.Medium) medium++;
            }
            string label = "'" + Plain(name) + "'";

            if (r.Overall != Severity.High)
            {
                var text = medium > 0 ? Loc.T("Haetae: 위험 항목 없음 · 주의 ") + medium + Loc.T("개") : Loc.T("Haetae: 위험·주의 항목 없음");
                if (open) w.ShowNotification(new GUIContent(text));
                Debug.Log("[Haetae] " + label + " — " + text.Substring("Haetae: ".Length)
                          + (medium > 0 ? Loc.T(". 자세한 내용은 Tools > Project Haetae > 가져오기 창의 검사 결과에서 확인할 수 있습니다.") : ""));
                return;
            }

            if (high > 6) risky.Add(Loc.T("· 외 ") + (high - 6) + Loc.T("개"));
            var body = label + Loc.T(" 패키지를 Haetae로 검사했습니다. 위험 파일 ") + high + Loc.T("개, 주의 파일 ") + medium + Loc.T("개가 있습니다.\n\n")
                       + string.Join("\n", risky.ToArray());
            if (!open)
            {
                Debug.LogWarning("[Haetae] " + body.Replace("\n\n", "\n"));
                if (EditorUtility.DisplayDialog(Loc.T("위험 항목이 있는 패키지"), body + Loc.T("\n\nUnity 가져오기 창은 이미 닫혔습니다."), Loc.T("자세히 보기"), Loc.T("닫기")))
                    HaetaeWindow.OpenUnityImport(r, null, Rescan(src, name));
                return;
            }
            int pick = EditorUtility.DisplayDialogComplex(Loc.T("위험 항목이 있는 패키지"),
                body + Loc.T("\n\n그대로 가져오면 이 파일들이 프로젝트에 들어오고, 가져오는 즉시 실행될 수 있습니다."),
                Loc.T("가져오기 취소"), Loc.T("그래도 계속"), Loc.T("자세히 보기"));
            if (pick == 0) Cancel(w);
            else if (pick == 2) HaetaeWindow.OpenUnityImport(r, w, Rescan(src, name));
            else w.ShowNotification(new GUIContent(Loc.T("Haetae: 위험 파일 ") + high + Loc.T("개")));
        }

        /// <summary>Unity's own Cancel: tells Unity the import was cancelled, then closes its window.</summary>
        internal static void Cancel(EditorWindow w)
        {
            if (w == null) return;
            try
            {
                if (CancelMethod != null)
                    CancelMethod.Invoke(null, new object[] { NameField != null ? NameField.GetValue(w) as string : "", ItemsField.GetValue(w) });
            }
            catch (Exception e) { Debug.LogWarning("[Haetae] " + e.GetBaseException().Message); }
            if (w != null) w.Close();
            if (lastWindow == null) { last = null; lastSrc = null; }
        }

        static string Plain(string s) { return (s ?? "").Replace("<", "‹").Replace(">", "›"); }

        sealed class ProjectFiles : IProjectContext
        {
            public string PathForGuid(string guid)
            {
                var p = AssetDatabase.GUIDToAssetPath(guid);
                return string.IsNullOrEmpty(p) ? null : p;
            }
            public bool FileExists(string p) { return p.StartsWith("Assets/") && File.Exists(p); }
        }
    }
}
