using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Haetae.UI
{
    /// <summary>메뉴, 프로젝트 창 드래그 가로채기, 검사 없이 가져올 때 알림.</summary>
    [InitializeOnLoad]
    static class Entry
    {
        const string InterceptKey = "Haetae.InterceptDrop";
        const string InterceptMenu = "Tools/Project Haetae/끌어 놓을 때 먼저 검사 ・ ドロップ時に先に検査";
        const string LangKey = "Haetae.Lang";
        const string MenuKo = "Tools/Project Haetae/Language/한국어";
        const string MenuJa = "Tools/Project Haetae/Language/日本語";
        internal static string ImportingThroughChecker;

        static Entry()
        {
            var saved = EditorPrefs.GetString(LangKey, "");
            Loc.Current = saved == "ja" ? Lang.Japanese : saved == "ko" ? Lang.Korean
                        : Application.systemLanguage == SystemLanguage.Japanese ? Lang.Japanese : Lang.Korean;
            DragAndDrop.AddDropHandler(OnProjectDrop);
            // Unity reports "started" as soon as its import window opens, so the note waits for a finished import.
            AssetDatabase.importPackageCompleted += OnImportCompleted;
            AssetDatabase.importPackageCancelled += OnImportEnded;
            AssetDatabase.importPackageFailed += (n, e) => OnImportEnded(n);
        }

        static bool Intercept { get { return EditorPrefs.GetBool(InterceptKey, true); } }

        [MenuItem("Tools/Project Haetae/검사 후 가져오기 ・ 検査してインポート...", priority = 0)]
        [MenuItem("Assets/Import Package/검사 후 가져오기 ・ 検査してインポート (Project Haetae)...", priority = 0)]
        static void OpenFromMenu() { HaetaeWindow.OpenHome(); }

        [MenuItem("Tools/Project Haetae/VCC 저장소 점검 ・ VCCリポジトリ点検...", priority = 1)]
        static void OpenVccAudit() { HaetaeWindow.OpenVccAudit(); }

        internal static string LastFolderForPicker() { return LastFolder(); }
        internal static void RememberFolder(string path) { EditorPrefs.SetString("Haetae.LastFolder", Path.GetDirectoryName(path)); }

        [MenuItem(InterceptMenu, priority = 20)]
        static void ToggleIntercept() { EditorPrefs.SetBool(InterceptKey, !Intercept); }

        [MenuItem(InterceptMenu, true)]
        static bool ToggleInterceptValidate() { Menu.SetChecked(InterceptMenu, Intercept); return true; }

        [MenuItem(MenuKo, priority = 40)] static void SetKorean() { SetLanguage(Lang.Korean); }
        [MenuItem(MenuJa, priority = 41)] static void SetJapanese() { SetLanguage(Lang.Japanese); }
        [MenuItem(MenuKo, true)] static bool KoValidate() { Menu.SetChecked(MenuKo, Loc.Current == Lang.Korean); return true; }
        [MenuItem(MenuJa, true)] static bool JaValidate() { Menu.SetChecked(MenuJa, Loc.Current == Lang.Japanese); return true; }

        internal static void SetLanguage(Lang lang)
        {
            if (Loc.Current == lang) return;
            Loc.Current = lang;
            EditorPrefs.SetString(LangKey, lang == Lang.Japanese ? "ja" : "ko");
            foreach (var w in Resources.FindObjectsOfTypeAll<HaetaeWindow>()) w.Relocalize();
        }

        static string LastFolder()
        {
            var f = EditorPrefs.GetString("Haetae.LastFolder", "");
            if (f.Length > 0 && Directory.Exists(f)) return f;
            var dl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            return Directory.Exists(dl) ? dl : "";
        }

        // 프로젝트 창에 .unitypackage를 끌어 놓으면 Unity가 바로 가져오기 전에 이 창을 먼저 띄운다.
        static DragAndDropVisualMode OnProjectDrop(int dragInstanceId, string dropUponPath, bool perform)
        {
            if (!Intercept) return DragAndDropVisualMode.None;
            string pkg = null;
            foreach (var p in DragAndDrop.paths)
                if (p.EndsWith(".unitypackage", StringComparison.OrdinalIgnoreCase) && File.Exists(p)) { pkg = p; break; }
            if (pkg == null) return DragAndDropVisualMode.None;
            if (perform)
            {
                DragAndDrop.AcceptDrag();
                var path = pkg;
                EditorApplication.delayCall += () => HaetaeWindow.Open(path);
            }
            return DragAndDropVisualMode.Copy;
        }

        static void OnImportCompleted(string packageName)
        {
            bool ours = ImportingThroughChecker != null;
            ImportingThroughChecker = null;
            if (ours || ImportWatch.Checked(packageName)) return;
            Debug.LogWarning("[Haetae] '" + (packageName ?? "").Replace("<", "‹").Replace(">", "›") + Loc.T("' 패키지를 검사 없이 가져왔습니다. ")
                             + Loc.T("다음부터는 Assets > Import Package > 검사 후 가져오기를 쓰거나, 파일을 프로젝트 창에 끌어다 놓으세요."));
        }

        static void OnImportEnded(string packageName) { ImportingThroughChecker = null; }
    }
}
