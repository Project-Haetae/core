using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace Haetae.UI
{
    public sealed class HaetaeWindow : EditorWindow
    {
        enum View { Summary, Flagged, Scripts, Libraries, Others, All, Runtime }

        sealed class Tile
        {
            public string Label; public string Hint; public Category[] Cats; public Severity Min;
            public Tile(string label, string hint, Severity min, params Category[] cats) { Label = label; Hint = hint; Min = min; Cats = cats; }
            public bool Match(PackageItem it) { foreach (var c in Cats) if (it.Has(c, Min)) return true; return false; }
        }

        static readonly Tile[] Tiles =
        {
            new Tile("자동 실행", "가져오자마자 실행", Severity.Low, Category.AutoRun),
            new Tile("인터넷 통신", "외부 서버 접속", Severity.Medium, Category.Network),
            new Tile("프로그램·시스템", "다른 프로그램, Windows API", Severity.Medium, Category.Process, Category.Native),
            new Tile("숨은 코드", "동적 로드, 난독화", Severity.Medium, Category.DynamicCode, Category.Obfuscation),
            new Tile("개인 정보", "토큰, 개인 폴더", Severity.Medium, Category.Credential, Category.FileSystem),
            new Tile("위장·덮어쓰기", "실행 파일, SDK 교체", Severity.Medium, Category.Executable, Category.Overwrite),
        };

        [SerializeField] string packagePath;
        [SerializeField] List<string> excluded = new List<string>();
        [SerializeField] View view;
        [SerializeField] int tileFilter = -1;
        [SerializeField] int catFilter = -1;   // a Category picked from a summary line, -1 for none
        [SerializeField] string selectedGuid;
        [SerializeField] bool showSource;
        [SerializeField] bool vccMode;   // showing the VCC repository check instead of a package
        [SerializeField] bool fromVcc;   // showing one package fetched from the repository check ("받아서 검사")
        [SerializeField] View vccView;
        [SerializeField] string vccSel;
        [NonSerialized] ScanReport vccBack;      // the repository check to go back to
        [NonSerialized] VccPackage fetchPkg;
        [NonSerialized] VpmFetch.Got fetched;     // kept in memory only (for a language change); never written to disk
        volatile string fetchProgress;
        [NonSerialized] bool unityMode;            // a result for a package in Unity's own import window (ImportWatch)
        [NonSerialized] EditorWindow unityImport;  // that window; null once it is closed
        [NonSerialized] Func<ScanReport> unityRescan;

        ScanReport report;
        Task<ScanReport> scanTask;
        DynamicReport dyn;
        Task<DynamicReport> dynTask;
        volatile string dynProgress;
        Vector2 runScroll;
        Vector2 navScroll, listScroll, detailScroll, summaryScroll;
        string[] sourceLines;
        HashSet<int> flaggedLines;
        string sourceFor;

        // ───────────── 열기 / 검사 ─────────────

        public static void Open(string path)
        {
            var w = Prepare();
            w.StartScan(path);
            w.Show();
            w.Focus();
        }

        /// <summary>Shows a result for the package open in Unity's own import window (null: that window has closed).</summary>
        internal static void OpenUnityImport(ScanReport r, EditorWindow importWindow, Func<ScanReport> rescan)
        {
            var w = Prepare();
            w.GoHome();
            w.unityMode = true; w.unityImport = importWindow; w.unityRescan = rescan;
            w.report = r;
            w.Show();
            w.Focus();
        }

        /// <summary>Opens the window on the start screen (drop a package there, or pick one).</summary>
        public static void OpenHome()
        {
            var w = Prepare();
            w.GoHome();
            w.Show();
            w.Focus();
        }

        /// <summary>Opens the window on the VCC repository check.</summary>
        public static void OpenVccAudit()
        {
            var w = Prepare();
            w.StartAudit();
            w.Show();
            w.Focus();
        }

        void StartAudit()
        {
            unityMode = false; unityImport = null; unityRescan = null;
            vccMode = true;
            fromVcc = false; vccBack = null; fetchPkg = null; fetched = null;
            packagePath = null;
            report = null;
            excluded.Clear();
            view = View.Summary;
            tileFilter = -1; catFilter = -1;
            selectedGuid = null;
            sourceFor = null;
            dyn = null;
            dynTask = null;
            string folder = VccAudit.DefaultFolder(), seen = VccAudit.DefaultSeenFile();
            scanTask = Task.Run(() => VccAudit.Run(folder, seen));
        }

        /// <summary>Runs the repository check again, keeping the page and selection.</summary>
        void RestartAudit()
        {
            var v = view; var sel = selectedGuid;
            StartAudit();
            view = v; selectedGuid = sel;
        }

        /// <summary>Back to the start screen (not while a sandbox run is going).</summary>
        void GoHome()
        {
            if (dynTask != null) return;
            unityMode = false; unityImport = null; unityRescan = null;
            packagePath = null; report = null; scanTask = null; dyn = null; vccMode = false;
            fromVcc = false; vccBack = null; fetchPkg = null; fetched = null;
            excluded.Clear(); view = View.Summary; tileFilter = -1; catFilter = -1; selectedGuid = null; sourceFor = null;
            dragKind = 0; dragGlow = 0;
            Repaint();
        }

        static HaetaeWindow Prepare()
        {
            bool fresh = !HasOpenInstances<HaetaeWindow>();
            var w = GetWindow<HaetaeWindow>();
            if (fresh && w.position.width < 1000) w.position = new Rect(w.position.x, w.position.y, 1100, 720);
            w.titleContent = new GUIContent("Project Haetae", EditorGUIUtility.IconContent("d_UnityEditor.InspectorWindow").image);
            w.minSize = new Vector2(880, 560);
            if (fresh) w.bootStart = EditorApplication.timeSinceStartup;
            return w;
        }

        // ───────────── 부팅 화면 ─────────────

        [NonSerialized] double bootStart = -1;
        const double BootLength = 1.6;
        bool Booting { get { return bootStart >= 0 && EditorApplication.timeSinceStartup - bootStart < BootLength; } }

        /// <summary>The haetae draws itself in a few strokes, then the name fades in. A click skips it.</summary>
        void DrawBoot(Rect r)
        {
            float t = (float)(EditorApplication.timeSinceStartup - bootStart);
            if (Event.current.type == EventType.MouseDown) { bootStart = -1; Event.current.Use(); Repaint(); return; }
            float draw = Ease(Mathf.Clamp01(t / 0.85f));
            float text = Ease(Mathf.Clamp01((t - 0.55f) / 0.45f));
            float outA = 1f - Mathf.Clamp01((t - 1.35f) / 0.25f);

            float size = Mathf.Min(150, r.height * 0.28f);
            var fig = new Rect(r.center.x - size / 2, r.center.y - size * 0.78f, size, size);
            var ink = Ink; ink.a = outA;
            LogoDrawer.Figure(fig, ink, 2.6f, draw);

            var big = new GUIStyle(sTitle) { fontSize = 26, alignment = TextAnchor.MiddleLeft };
            var light = new GUIStyle(big) { fontStyle = FontStyle.Normal };
            float pw = light.CalcSize(new GUIContent("Project ")).x, hw = big.CalcSize(new GUIContent("Haetae")).x;
            float x = r.center.x - (pw + hw) / 2, y = fig.yMax + 14 + (1 - text) * 8;
            var sub = Sub; sub.a = text * outA; ink.a = text * outA;
            Label(new Rect(x, y, pw, 36), "Project ", light, sub);
            Label(new Rect(x + pw, y, hw + 4, 36), "Haetae", big, ink);
        }

        static float Ease(float x) { return 1 - (1 - x) * (1 - x) * (1 - x); }

        /// <summary>"받아서 검사": the newest zip of one package, from VCC's cache or the listed https address, checked in memory.</summary>
        void StartFetch(VccPackage p)
        {
            if (dynTask != null || scanTask != null) return;
            vccBack = report; vccView = view; vccSel = selectedGuid;
            unityMode = false; unityImport = null; unityRescan = null;
            vccMode = false; fromVcc = true; fetchPkg = p; fetched = null; fetchProgress = null;
            packagePath = null; report = null; excluded.Clear();
            view = View.Summary; tileFilter = -1; catFilter = -1; selectedGuid = null; sourceFor = null; dyn = null; dynTask = null;
            var o = new FetchOptions { VccFolder = VccAudit.DefaultFolder() };
            scanTask = Task.Run(() =>
            {
                var g = VpmFetch.Get(p, o, s => fetchProgress = s);
                fetched = g;
                return VpmFetch.Check(p, g);
            });
        }

        /// <summary>Back from a fetched package to the repository check, on the same page.</summary>
        void BackToVcc()
        {
            if (dynTask != null) return;
            var back = vccBack; var v = vccView; var sel = vccSel;
            fromVcc = false; fetchPkg = null; fetched = null; scanTask = null; dyn = null;
            if (back != null)
            {
                report = back; vccBack = null; vccMode = true; packagePath = null;
                excluded.Clear(); tileFilter = -1; catFilter = -1; sourceFor = null;
            }
            else StartAudit();
            view = v; selectedGuid = sel;
            Repaint();
        }

        void StartScan(string path)
        {
            unityMode = false; unityImport = null; unityRescan = null;
            vccMode = false;
            fromVcc = false; vccBack = null; fetchPkg = null; fetched = null;
            packagePath = path;
            report = null;
            excluded.Clear();
            view = View.Summary;
            tileFilter = -1; catFilter = -1;
            selectedGuid = null;
            sourceFor = null;
            dyn = null;
            dynTask = null;
            scanTask = Task.Run(() => Scanner.ScanFile(path));
        }

        bool clearedByLanguage;

        /// <summary>When the language changes, scan again so every result is redone in the new language (the file selection is kept).</summary>
        internal void Relocalize()
        {
            sTitle = null; // rebuild the styles
            if (unityMode)
            {
                if (dynTask == null && scanTask == null && unityRescan != null) { var uv = view; var us = selectedGuid; report = null; dyn = null; scanTask = Task.Run(unityRescan); view = uv; selectedGuid = us; }
                Repaint();
                return;
            }
            if (vccMode) { if (dynTask == null) RestartAudit(); Repaint(); return; }
            if (fromVcc)
            {
                if (dynTask != null) { Repaint(); return; }
                vccBack = null; // redone in the new language when going back
                if (fetched != null && fetchPkg != null && scanTask == null)
                {
                    var p = fetchPkg; var g = fetched;
                    var fv = view; var fsel = selectedGuid;
                    bool had = dyn != null;
                    report = null; dyn = null;
                    scanTask = Task.Run(() => VpmFetch.Check(p, g));
                    view = fv; selectedGuid = fsel; clearedByLanguage = had;
                }
                Repaint();
                return;
            }
            if (string.IsNullOrEmpty(packagePath) || !File.Exists(packagePath) || dynTask != null) { Repaint(); return; }
            var keep = new List<string>(excluded);
            var v = view; var sel = selectedGuid; var tf = tileFilter;
            bool hadDyn = dyn != null;
            StartScan(packagePath);
            excluded.AddRange(keep); view = v; selectedGuid = sel; tileFilter = tf;
            clearedByLanguage = hadDyn;
            Repaint();
        }

        void OnEnable()
        {
            // 스크립트 재컴파일 뒤에도 같은 패키지를 다시 보여 준다.
            if (report == null && scanTask == null && fromVcc) { BackToVcc(); return; } // the fetched zip lived only in memory
            if (report == null && scanTask == null && vccMode) { RestartAudit(); return; }
            if (report == null && scanTask == null && !string.IsNullOrEmpty(packagePath) && File.Exists(packagePath))
            {
                var keep = new List<string>(excluded);
                var v = view; var sel = selectedGuid; var tf = tileFilter;
                StartScan(packagePath);
                excluded.AddRange(keep); view = v; selectedGuid = sel; tileFilter = tf;
            }
        }

        void Update()
        {
            if (bootStart >= 0)
            {
                if (Booting) { Repaint(); return; }
                bootStart = -1;
                Repaint();
            }
            if (report == null && scanTask == null && dragGlow > 0) Repaint(); // let the drop card's glow settle
            if (dynTask != null)
            {
                if (!dynTask.IsCompleted) { Repaint(); return; }
                dyn = dynTask.IsFaulted ? new DynamicReport { Error = dynTask.Exception.GetBaseException().Message } : dynTask.Result;
                dynTask = null;
                if (dyn.Error != null) Debug.LogWarning(Loc.T("[Haetae] 실행해 보기: ") + Plain(dyn.Error));
                Repaint();
                return;
            }
            if (scanTask == null) return;
            if (!scanTask.IsCompleted) { Repaint(); return; }
            if (scanTask.IsFaulted && fromVcc)
            {
                var why = scanTask.Exception.GetBaseException().Message;
                var what = fetchPkg != null ? VccAudit.Show(fetchPkg.Name) + " " + VccAudit.Show(fetchPkg.Version) : "";
                scanTask = null;
                EditorUtility.DisplayDialog(Loc.T("받아서 검사"), Loc.T("패키지를 받지 못했습니다.\n\n") + what + "\n" + why, Loc.T("닫기"));
                BackToVcc();
                return;
            }
            if (scanTask.IsFaulted)
            {
                report = new ScanReport { PackagePath = packagePath, PackageName = Path.GetFileName(packagePath), Error = scanTask.Exception.GetBaseException().Message };
                report.PackageFindings.Add(new Finding { RuleId = "pkg.broken", Severity = Severity.High, Category = Category.Other, Title = Loc.T("검사 중 오류"), Detail = report.Error });
            }
            else
            {
                report = scanTask.Result;
                try { Scanner.ApplyProject(report, new UnityProject()); }
                catch (Exception e) { Debug.LogException(e); }
            }
            scanTask = null;
            Repaint();
        }

        sealed class UnityProject : IProjectContext
        {
            public string PathForGuid(string guid)
            {
                var p = AssetDatabase.GUIDToAssetPath(guid);
                return string.IsNullOrEmpty(p) ? null : p;
            }
            public bool FileExists(string p) { return p.StartsWith("Assets/") && File.Exists(p); }
        }

        // ───────────── 색 / 스타일 ─────────────

        static bool Dark { get { return EditorGUIUtility.isProSkin; } }
        static Color Hex(string h) { Color c; ColorUtility.TryParseHtmlString(h, out c); return c; }
        static Color Bg { get { return Dark ? Hex("#262626") : Hex("#FFFFFF"); } }
        static Color NavBg { get { return Dark ? Hex("#1E1E1E") : Hex("#F1F2F4"); } }
        static Color Line { get { return Dark ? Hex("#3A3A3A") : Hex("#DFE1E5"); } }
        static Color Ink { get { return Dark ? Hex("#E8E8E8") : Hex("#1E2124"); } }
        static Color Sub { get { return Dark ? Hex("#9A9A9A") : Hex("#6B7078"); } }
        static Color Faint { get { return Dark ? Hex("#2F2F2F") : Hex("#F6F7F8"); } }
        static Color Hover { get { return Dark ? Hex("#323232") : Hex("#EEF0F2"); } }
        static Color Selected { get { return Dark ? Hex("#2D3A33") : Hex("#E9F6EF"); } }

        static Color SevColor(Severity s)
        {
            switch (s)
            {
                case Severity.High: return Dark ? Hex("#F06A6A") : Hex("#D93B3B");
                case Severity.Medium: return Dark ? Hex("#F2AE3D") : Hex("#C77D00");
                case Severity.Low: return Dark ? Hex("#7FA7E0") : Hex("#3F6FB5");
                default: return Dark ? Hex("#43C383") : Hex("#14995A");
            }
        }

        static string SevLabel(Severity s)
        {
            switch (s) { case Severity.High: return Loc.T("위험"); case Severity.Medium: return Loc.T("주의"); case Severity.Low: return Loc.T("참고"); default: return Loc.T("정보"); }
        }

        GUIStyle sTitle, sHeadline, sBody, sSub, sSmall, sBold, sNav, sNavOn, sMono, sTileNum, sTileLabel, sChip, sButton, sPrimary;
        Font mono;

        void Styles()
        {
            if (sTitle != null && sTitle.normal.textColor == Ink) return;
            sTitle = new GUIStyle(EditorStyles.label) { fontSize = 15, fontStyle = FontStyle.Bold };
            sHeadline = new GUIStyle(EditorStyles.label) { fontSize = 22, alignment = TextAnchor.MiddleCenter, wordWrap = true };
            sBody = new GUIStyle(EditorStyles.label) { fontSize = 12, wordWrap = true, richText = false };
            sSub = new GUIStyle(sBody) { };
            sSmall = new GUIStyle(EditorStyles.label) { fontSize = 11 };
            sBold = new GUIStyle(EditorStyles.label) { fontSize = 12, fontStyle = FontStyle.Bold, wordWrap = true };
            sNav = new GUIStyle(EditorStyles.label) { fontSize = 12, alignment = TextAnchor.MiddleLeft, padding = new RectOffset(16, 8, 0, 0) };
            sNavOn = new GUIStyle(sNav) { fontStyle = FontStyle.Bold };
            if (mono == null) mono = Font.CreateDynamicFontFromOSFont(new[] { "Consolas", "D2Coding", "Menlo", "Courier New" }, 12);
            sMono = new GUIStyle(EditorStyles.label) { font = mono, fontSize = 12, richText = false, clipping = TextClipping.Clip };
            sTileNum = new GUIStyle(EditorStyles.label) { fontSize = 22, alignment = TextAnchor.MiddleCenter };
            sTileLabel = new GUIStyle(EditorStyles.label) { fontSize = 12, alignment = TextAnchor.MiddleCenter, wordWrap = true };
            sChip = new GUIStyle(EditorStyles.label) { fontSize = 10, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            sButton = new GUIStyle(GUI.skin.button) { fontSize = 12, fixedHeight = 30, padding = new RectOffset(14, 14, 4, 4) };
            sPrimary = new GUIStyle(sButton) { fontStyle = FontStyle.Bold };
            foreach (var s in new[] { sTitle, sBody, sBold, sNav, sNavOn, sMono, sTileLabel }) s.normal.textColor = Ink;
            // Text from the package (file names, strings, run log) is never interpreted as rich text.
            foreach (var s in new[] { sTitle, sHeadline, sBody, sSub, sSmall, sBold, sNav, sNavOn, sMono, sTileNum, sTileLabel, sChip }) s.richText = false;
            foreach (var s in new[] { sSub, sSmall }) s.normal.textColor = Sub;
            sChip.normal.textColor = Color.white;
        }

        static void Fill(Rect r, Color c) { EditorGUI.DrawRect(r, c); }

        static void Round(Rect r, Color c, float radius)
        {
            GUI.DrawTexture(r, Texture2D.whiteTexture, ScaleMode.StretchToFill, false, 0, c, 0, radius);
        }

        static void RoundBorder(Rect r, Color c, float width, float radius)
        {
            GUI.DrawTexture(r, Texture2D.whiteTexture, ScaleMode.StretchToFill, false, 0, c, width, radius);
        }

        static void Label(Rect r, string text, GUIStyle style, Color color)
        {
            var old = style.normal.textColor;
            style.normal.textColor = color;
            GUI.Label(r, text, style);
            style.normal.textColor = old;
        }

        // ───────────── 그리기 ─────────────

        void OnGUI()
        {
            Styles();
            var full = new Rect(0, 0, position.width, position.height);
            Fill(full, Bg);
            if (Booting) { DrawBoot(full); return; }

            const float headerH = 52, navW = 168, footerH = 58;
            DrawHeader(new Rect(0, 0, full.width, headerH));
            Fill(new Rect(0, headerH, full.width, 1), Line);

            if (report == null && scanTask == null)
            {
                DrawHome(new Rect(0, headerH + 1, full.width, full.height - headerH - 1));
                return;
            }
            if (report == null)
            {
                DrawBusy(new Rect(0, headerH + 1, full.width, full.height - headerH - 1));
                return;
            }
            if (dynTask != null)
            {
                // During the run the background thread updates the results, so only the progress screen is shown.
                DrawRunning(new Rect(0, headerH + 1, full.width, full.height - headerH - 1));
                return;
            }

            var navRect = new Rect(0, headerH + 1, navW, full.height - headerH - 1);
            DrawNav(navRect);
            Fill(new Rect(navW, headerH + 1, 1, navRect.height), Line);

            var main = new Rect(navW + 1, headerH + 1, full.width - navW - 1, full.height - headerH - 1 - footerH);
            if (view == View.Summary) DrawSummary(main);
            else if (view == View.Runtime) DrawRuntime(main);
            else DrawFiles(main);

            var foot = new Rect(navW + 1, full.height - footerH, full.width - navW - 1, footerH);
            Fill(new Rect(foot.x, foot.y, foot.width, 1), Line);
            DrawFooter(foot);
        }

        void DrawHeader(Rect r)
        {
            // Logo: the line-drawn haetae, then "Project Haetae" with the name in bold.
            LogoDrawer.Figure(new Rect(14, r.y + (r.height - 38) / 2, 38, 38), Ink, 1.5f);
            var light = new GUIStyle(sTitle) { fontStyle = FontStyle.Normal };
            float pw = light.CalcSize(new GUIContent("Project ")).x, hw = sTitle.CalcSize(new GUIContent("Haetae")).x;
            Label(new Rect(56, r.y, pw, r.height), "Project ", light, Sub);
            Label(new Rect(56 + pw, r.y, hw + 4, r.height), "Haetae", sTitle, Ink);
            // The logo takes you back to the start screen.
            var logoRect = new Rect(10, r.y + 4, 50 + pw + hw, r.height - 8);
            if (report != null || scanTask != null)
            {
                EditorGUIUtility.AddCursorRect(logoRect, MouseCursor.Link);
                if (Event.current.type == EventType.MouseDown && logoRect.Contains(Event.current.mousePosition)) { GoHome(); Event.current.Use(); GUIUtility.ExitGUI(); }
            }
            var langRect = new Rect(64 + pw + hw, r.y + (r.height - 20) / 2, 64, 20);
            if (GUI.Button(langRect, Loc.Current == Lang.Korean ? "日本語" : "한국어", EditorStyles.miniButton))
                Entry.SetLanguage(Loc.Current == Lang.Korean ? Lang.Japanese : Lang.Korean);
            // A visible way back to the start screen (the logo does the same, but nobody knows that).
            float afterLang = langRect.xMax;
            if (report != null || scanTask != null)
            {
                var homeRect = new Rect(langRect.xMax + 6, langRect.y, 76, 20);
                using (new EditorGUI.DisabledScope(dynTask != null))
                    if (GUI.Button(homeRect, Loc.T("처음 화면"), EditorStyles.miniButton)) { GoHome(); GUIUtility.ExitGUI(); }
                afterLang = homeRect.xMax;
            }
            var name = report != null ? report.PackageName : (packagePath != null ? Path.GetFileName(packagePath) : "");
            var btn = new Rect(r.xMax - 120, r.y + 12, 104, 28);
            // A package fetched from the repository check leaves by "← 저장소 점검으로" at the bottom; no second way out here.
            bool openOther = report != null && !fromVcc;
            var runBtn = openOther ? new Rect(btn.x - 120, btn.y, 112, 28) : new Rect(r.xMax - 128, btn.y, 112, 28);
            bool canRun = report != null && CodeCount() > 0 && Sandbox.Supported;
            bool again = vccMode && report != null;
            var nameRect = new Rect(afterLang + 16, r.y, (canRun || again ? runBtn.x : openOther ? btn.x : r.xMax - 8) - afterLang - 28, r.height);
            if (again && GUI.Button(runBtn, Loc.T("다시 점검"))) { RestartAudit(); GUIUtility.ExitGUI(); }
            if (canRun)
            {
                using (new EditorGUI.DisabledScope(dynTask != null))
                    if (GUI.Button(runBtn, dyn == null ? Loc.T("실행해 보기") : Loc.T("다시 실행해 보기"))) StartDynamic();
            }
            Label(nameRect, name, new GUIStyle(sSub) { alignment = TextAnchor.MiddleRight, wordWrap = false, clipping = TextClipping.Clip }, Sub);
            // The start screen has its own "파일 고르기..." in the middle; only offer another file once there is a result.
            if (openOther && GUI.Button(btn, Loc.T("다른 파일 열기")))
            {
                var p = PickPackage(packagePath != null ? Path.GetDirectoryName(packagePath) : Entry.LastFolderForPicker());
                if (!string.IsNullOrEmpty(p)) { Entry.RememberFolder(p); StartScan(p); GUIUtility.ExitGUI(); }
            }
            HandleWindowDrop(new Rect(0, 0, position.width, position.height));
        }

        void HandleWindowDrop(Rect r)
        {
            var e = Event.current;
            if (e.type == EventType.DragExited || (e.type == EventType.MouseMove && dragKind != 0)) { dragKind = 0; Repaint(); }
            if ((e.type != EventType.DragUpdated && e.type != EventType.DragPerform) || !r.Contains(e.mousePosition)) return;
            string pkg = null;
            foreach (var p in DragAndDrop.paths) if (Scannable(p)) pkg = p;
            int kind = pkg != null ? 1 : -1;
            if (kind != dragKind) { dragKind = kind; Repaint(); }
            if (pkg == null) { DragAndDrop.visualMode = DragAndDropVisualMode.Rejected; e.Use(); return; }
            DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
            if (e.type == EventType.DragPerform) { DragAndDrop.AcceptDrag(); dragKind = 0; StartScan(pkg); }
            e.Use();
        }

        static bool Scannable(string p)
        {
            return p.EndsWith(".unitypackage", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        }

        static string PickPackage(string folder)
        {
            return EditorUtility.OpenFilePanelWithFilters(Loc.T("검사할 패키지 선택"), folder,
                new[] { Loc.T("Unity 패키지 (.unitypackage, VPM .zip)"), "unitypackage,zip", Loc.T("모든 파일"), "*" });
        }

        /// <summary>VCC가 받아 둔 VPM zip이 있는 곳. 없으면 null.</summary>
        // ───────────── 첫 화면: 끌어 놓기 ─────────────

        [NonSerialized] int dragKind;      // 0 nothing, 1 a .unitypackage is over the window, -1 something else
        [NonSerialized] float dragGlow;    // eases toward 1 while a package hovers
        [NonSerialized] double lastFrame;

        void DrawHome(Rect r)
        {
            // Ease the highlight in and out instead of snapping.
            double now = EditorApplication.timeSinceStartup;
            float dt = Mathf.Clamp((float)(now - lastFrame), 0, 0.1f);
            if (Event.current.type == EventType.Repaint) lastFrame = now;
            float target = dragKind == 1 ? 1 : 0;
            if (Event.current.type == EventType.Repaint && !Mathf.Approximately(dragGlow, target))
            {
                dragGlow = Mathf.MoveTowards(dragGlow, target, dt * 6f);
                Repaint();
            }
            var accent = SevColor(Severity.Info);
            var bad = SevColor(Severity.High);

            float w = Mathf.Min(560, r.width - 80), h = Mathf.Min(300, r.height - 170);
            var card = new Rect(r.center.x - w / 2, r.y + Mathf.Max(28, (r.height - h) / 2), w, h);
            float lift = dragGlow * 4;
            card.y -= lift;

            var edge = dragKind == -1 ? bad : Color.Lerp(Line, accent, dragGlow);
            Round(card, Color.Lerp(Faint, Color.Lerp(Faint, accent, Dark ? 0.12f : 0.08f), dragGlow), 14);
            DashedRound(card, edge, dragGlow > 0.5f ? 2f : 1.5f, 14);

            // The haetae, sitting in the card; it lifts its head (moves up a little) when a package hovers.
            float fs = Mathf.Min(92, h * 0.34f);
            var fig = new Rect(card.center.x - fs / 2, card.y + 30 - dragGlow * 6, fs, fs);
            LogoDrawer.Figure(fig, Color.Lerp(Sub, accent, dragGlow), 2f);

            string head, sub;
            Color headColor = Ink;
            if (dragKind == -1) { head = Loc.T(".unitypackage나 VPM .zip 파일만 열 수 있습니다"); sub = Loc.T("Unity 패키지 파일을 끌어다 놓아 주세요."); headColor = bad; }
            else if (dragKind == 1) { head = Loc.T("놓으면 바로 검사합니다"); sub = Loc.T("아직 프로젝트에는 아무것도 들어가지 않습니다."); headColor = accent; }
            else { head = Loc.T("여기에 .unitypackage나 VPM .zip을 끌어다 놓으세요"); sub = Loc.T("가져오기 전에 파일 내용을 먼저 검사합니다."); }
            var hs = new GUIStyle(sHeadline) { fontSize = 18 };
            Label(new Rect(card.x + 20, fig.yMax + 18, card.width - 40, 28), head, hs, headColor);
            Label(new Rect(card.x + 20, fig.yMax + 48, card.width - 40, 20), sub, new GUIStyle(sSub) { alignment = TextAnchor.MiddleCenter }, Sub);

            // Or pick a file.
            string pick = Loc.T("파일 고르기...");
            float bw = Mathf.Max(132, sButton.CalcSize(new GUIContent(pick)).x + 12);
            var or = new Rect(card.x, fig.yMax + 80, card.width, 18);
            Label(or, Loc.T("또는"), new GUIStyle(sSmall) { alignment = TextAnchor.MiddleCenter }, Sub);
            // Two choices only: a file, or the VCC repositories (whose page can also fetch a package or read VCC's cache).
            float vw = 0, gap = 0;
            bool canAudit = VccAudit.Available(VccAudit.DefaultFolder());
            string audit = Loc.T("VCC 저장소 점검");
            float aw = canAudit ? Mathf.Max(120, sButton.CalcSize(new GUIContent(audit)).x + 12) : 0, agap = canAudit ? 8 : 0;
            var pickRect = new Rect(card.center.x - (bw + gap + vw + agap + aw) / 2, or.yMax + 6, bw, 30);
            if (canAudit && dragKind == 0 && GUI.Button(new Rect(pickRect.xMax + gap + vw + agap, pickRect.y, aw, 30),
                    new GUIContent(audit, Loc.T("VCC에 추가한 저장소들이 다른 작성자의 패키지를 덮어쓰거나, 이미 있던 버전의 파일을 바꿨는지 살핍니다. 인터넷에 접속하지 않고 받아 둔 목록만 읽습니다.")), sButton))
            {
                StartAudit(); GUIUtility.ExitGUI();
            }
            if (dragKind == 0 && GUI.Button(pickRect, pick, sPrimary))
            {
                var p = PickPackage(Entry.LastFolderForPicker());
                if (!string.IsNullOrEmpty(p)) { Entry.RememberFolder(p); StartScan(p); GUIUtility.ExitGUI(); }
            }
        }

        /// <summary>A rounded rectangle outline made of short dashes.</summary>
        static void DashedRound(Rect r, Color c, float width, float radius)
        {
            if (Event.current.type != EventType.Repaint) return;
            var pts = new List<Vector2>();
            int arc = 8;
            Action<Vector2, float> corner = (center, start) =>
            {
                for (int i = 0; i <= arc; i++) { float a = (start + 90f * i / arc) * Mathf.Deg2Rad; pts.Add(center + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * radius); }
            };
            corner(new Vector2(r.xMax - radius, r.y + radius), -90);
            corner(new Vector2(r.xMax - radius, r.yMax - radius), 0);
            corner(new Vector2(r.x + radius, r.yMax - radius), 90);
            corner(new Vector2(r.x + radius, r.y + radius), 180);
            pts.Add(pts[0]);
            // Walk the outline and draw alternating 8px dashes / 6px gaps.
            var old = Handles.color; Handles.color = c;
            float dash = 8, gap = 6, pos = 0; bool on = true;
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                Vector2 a = pts[i], b = pts[i + 1];
                float len = Vector2.Distance(a, b), done = 0;
                while (done < len)
                {
                    float left = (on ? dash : gap) - pos, step = Mathf.Min(left, len - done);
                    if (on) Handles.DrawAAPolyLine(width, (Vector3)Vector2.Lerp(a, b, done / len), (Vector3)Vector2.Lerp(a, b, (done + step) / len));
                    done += step; pos += step;
                    if (pos >= (on ? dash : gap) - 0.001f) { pos = 0; on = !on; }
                }
            }
            Handles.color = old;
        }

        void DrawBusy(Rect r)
        {
            var c = new Vector2(r.center.x, r.y + r.height * 0.42f);
            float t = (float)(EditorApplication.timeSinceStartup % 1.2) / 1.2f;
            Handles.color = Line;
            DrawRing(c, 44, 5, 0, 360);
            Handles.color = SevColor(Severity.Info);
            DrawRing(c, 44, 5, t * 360f, 90);
            var center = new GUIStyle(sSub) { alignment = TextAnchor.MiddleCenter };
            if (fromVcc)
            {
                Label(new Rect(r.x, c.y + 64, r.width, 30), Loc.T("패키지를 받아서 검사하는 중입니다"), sHeadline, Ink);
                Label(new Rect(r.x, c.y + 96, r.width, 20), Loc.T("받은 파일은 메모리에서만 읽습니다. 디스크에 저장하거나 설치하지 않습니다."), center, Sub);
                var pr = fetchProgress;
                if (!string.IsNullOrEmpty(pr)) Label(new Rect(r.x, c.y + 118, r.width, 20), pr, center, Sub);
                return;
            }
            Label(new Rect(r.x, c.y + 64, r.width, 30), vccMode ? Loc.T("저장소 목록을 읽는 중입니다") : Loc.T("패키지를 여는 중입니다"), sHeadline, Ink);
            Label(new Rect(r.x, c.y + 96, r.width, 20), vccMode ? Loc.T("VCC에 저장된 목록만 확인합니다. 인터넷에는 연결하지 않습니다.") : Loc.T("파일을 풀거나 실행하지 않고 내용만 읽습니다."), center, Sub);
        }

        static void DrawRing(Vector2 c, float radius, float width, float startDeg, float sweepDeg)
        {
            int seg = Mathf.Max(8, (int)(sweepDeg / 4));
            var pts = new Vector3[seg + 1];
            for (int i = 0; i <= seg; i++)
            {
                float a = (startDeg + sweepDeg * i / seg - 90) * Mathf.Deg2Rad;
                pts[i] = new Vector3(c.x + Mathf.Cos(a) * radius, c.y + Mathf.Sin(a) * radius, 0);
            }
            Handles.DrawAAPolyLine(width, pts);
        }

        // 왼쪽 메뉴
        void DrawNav(Rect r)
        {
            Fill(r, NavBg);
            float y = r.y + 10;
            NavItem(ref y, r, View.Summary, Loc.T("요약"), -1);
            y += 6;
            Fill(new Rect(r.x + 16, y, r.width - 32, 1), Line);
            y += 10;
            if (report.Vcc != null)
            {
                NavItem(ref y, r, View.Flagged, Loc.T("확인할 저장소"), Count(i => i.MaxSeverity >= Severity.Medium));
                NavItem(ref y, r, View.All, Loc.T("전체 저장소"), report.Items.Count);
                Label(new Rect(r.x + 16, r.yMax - 92, r.width - 28, 84), Loc.T("VCC에 저장된 목록만 확인했습니다. 인터넷 연결이나 설치는 하지 않습니다."),
                    new GUIStyle(sSmall) { wordWrap = true }, Sub);
                return;
            }
            NavItem(ref y, r, View.Flagged, Loc.T("위험·주의 파일"), Count(i => i.MaxSeverity >= Severity.Medium));
            NavItem(ref y, r, View.Scripts, Loc.T("스크립트"), Count(IsScript));
            NavItem(ref y, r, View.Libraries, Loc.T("라이브러리 (DLL)"), Count(IsLibrary));
            NavItem(ref y, r, View.Others, Loc.T("그 밖의 파일"), Count(i => !IsScript(i) && !IsLibrary(i) && i.Kind != ItemKind.Folder));
            NavItem(ref y, r, View.All, Loc.T("전체 파일"), Count(i => i.Kind != ItemKind.Folder));
            y += 6;
            Fill(new Rect(r.x + 16, y, r.width - 32, 1), Line);
            y += 10;
            NavItem(ref y, r, View.Runtime, Loc.T("실행 기록"), dyn == null ? -1 : RiskyEvents());

            // Before a run, the summary's hint already says this when there is something to check.
            var note = new Rect(r.x + 16, r.yMax - 92, r.width - 28, 84);
            if (dyn == null && NextHint()) return;
            Label(note, dyn == null
                ? Loc.T("지금 결과는 내용만 읽은 것입니다. '실행해 보기'를 누르면 격리된 곳에서 실제로 돌려 볼 수 있습니다.")
                : Loc.T("읽은 결과와 실행해 본 결과를 합쳤습니다. 그래도 '찾지 못함'이 '안전함'을 뜻하지는 않습니다."),
                new GUIStyle(sSmall) { wordWrap = true }, Sub);
        }

        void NavItem(ref float y, Rect nav, View v, string label, int count)
        {
            var row = new Rect(nav.x, y, nav.width, 36);
            bool on = view == v;
            if (on) { Fill(row, Bg); Fill(new Rect(row.x, row.y, 3, row.height), StatusColor()); }
            else if (row.Contains(Event.current.mousePosition)) { Fill(row, Hover); Repaint(); }
            Label(row, label, on ? sNavOn : sNav, on ? Ink : Sub);
            if (count >= 0)
            {
                var cr = new Rect(row.xMax - 44, row.y, 32, row.height);
                Label(cr, count.ToString(), new GUIStyle(sSmall) { alignment = TextAnchor.MiddleRight }, ((v == View.Flagged || v == View.Runtime) && count > 0) ? SevColor(v == View.Runtime ? WorstEvent() : report.Overall) : Sub);
            }
            if (Event.current.type == EventType.MouseDown && row.Contains(Event.current.mousePosition))
            {
                view = v; tileFilter = -1; catFilter = -1; listScroll = Vector2.zero; Event.current.Use();
            }
            y += row.height;
        }

        int Count(Func<PackageItem, bool> f) { int n = 0; foreach (var i in report.Items) if (f(i)) n++; return n; }
        static bool IsScript(PackageItem i) { return i.Kind == ItemKind.Script || i.Kind == ItemKind.AssemblyDef || i.Kind == ItemKind.CompilerConfig; }
        static bool IsLibrary(PackageItem i) { return i.Kind == ItemKind.ManagedDll || i.Kind == ItemKind.NativeBinary; }

        Color StatusColor() { return SevColor(Status()); }

        // A package with 위험 or 주의 ends its summary with what to do next.
        bool NextHint() { return report != null && report.Vcc == null && Status() >= Severity.Medium; }

        Severity Status()
        {
            var o = report.Overall;
            return o <= Severity.Low ? Severity.Info : o;
        }

        // 요약 화면
        void DrawSummary(Rect r)
        {
            var status = Status();
            var color = SevColor(status);
            int high = report.CountItems(Severity.High), med = report.CountItems(Severity.Medium);
            // package-level findings (VPM manifest, broken archive...) count as items too
            foreach (var f in report.PackageFindings) { if (f.Severity == Severity.High) high++; else if (f.Severity == Severity.Medium) med++; }

            bool vcc = report.Vcc != null;
            float tilesH = 0;   // the capability lines in the summary replaced the tiles
            var top = new Rect(r.x, r.y, r.width, r.height - tilesH);
            // Top-left: a bare mark (! or ✓, no ring) beside the headline.
            float pad = 28, y0 = top.y + 26;
            var ic = new Vector2(r.x + pad + 8, y0 + 17);
            Handles.color = color;
            if (status == Severity.Info)
                Handles.DrawAAPolyLine(4.5f, new Vector3(ic.x - 9, ic.y), new Vector3(ic.x - 3, ic.y + 7), new Vector3(ic.x + 10, ic.y - 8));
            else
            {
                Handles.DrawAAPolyLine(5f, new Vector3(ic.x, ic.y - 14), new Vector3(ic.x, ic.y + 4));
                Round(new Rect(ic.x - 3, ic.y + 10, 6, 6), color, 3);
            }
            float tx = r.x + pad + 28, tw = r.width - pad * 2 - 28;

            string headline, sub;
            if (report.Error != null && report.Items.Count == 0)
            {
                headline = vcc ? Loc.T("저장소 목록을 읽지 못했습니다.") : Loc.T("패키지를 읽지 못했습니다.");
                sub = report.Error;
            }
            else if (status == Severity.High)
            {
                // A package: say what it does, not how many files (six copies of one native library are one thing to check).
                headline = vcc ? Loc.T("위험할 수 있는 항목이 ") + high + Loc.T("개 있습니다.")
                               : Headline(Severity.High, Loc.T("위험할 수 있는 기능: "), sHeadline, tw);
                // a package: how to judge is the hint under the lines, and installing is the bottom bar
                sub = vcc ? Loc.T("VCC에서 패키지를 추가하거나 업데이트하기 전에, 아래 저장소를 확인하세요.")
                    : report.IsVpm ? null : Loc.T("필요 없는 파일은 빼고 가져올 수 있습니다.");
            }
            else if (status == Severity.Medium)
            {
                headline = vcc ? Loc.T("확인이 필요한 항목이 ") + med + Loc.T("개 있습니다.")
                               : Headline(Severity.Medium, Loc.T("확인이 필요한 기능: "), sHeadline, tw);
                sub = vcc ? Loc.T("정상 저장소에서도 볼 수 있는 상태입니다. 어느 저장소에서 오는 패키지인지 확인하세요.")
                    : Loc.T("대부분 정상 도구에서도 쓰는 기능입니다.");
            }
            else if (vcc)
            {
                headline = Loc.T("저장소에서 알려진 위험 신호를 찾지 못했습니다.");
                sub = report.Vcc.SeenAt.HasValue ? Loc.T("다음에 다시 점검하면, 그사이 새로 올라오거나 바뀐 버전을 알려 드립니다.")
                    : Loc.T("아래 '지금 목록을 기준으로 삼기'를 누르면, 다음 점검부터 그사이 바뀐 점을 알려 드립니다.");
            }
            else
            {
                headline = Loc.T("알려진 위험 신호를 찾지 못했습니다.");
                sub = CodeCount() > 0 ? Loc.T("다만 실행되는 코드가 들어 있습니다. 믿을 수 있는 곳에서 받은 패키지인지 확인하세요.") : Loc.T("실행되는 코드가 없는 패키지입니다.");
            }
            Label(new Rect(tx, y0, tw, 34), headline, new GUIStyle(sHeadline) { alignment = TextAnchor.MiddleLeft }, color);
            if (vcc)
                Label(new Rect(tx, y0 + 36, tw, 20),
                    Loc.T("저장소 ") + report.Items.Count + Loc.T("개   |   패키지 ") + report.Vcc.Packages + Loc.T("개   |   버전 ") + report.Vcc.Versions
                    + Loc.T("개   |   해시 없는 버전 ") + report.Vcc.NoSha + Loc.T("개   |   검사 ") + report.Seconds.ToString("0.00") + Loc.T("초"),
                    new GUIStyle(sSmall) { alignment = TextAnchor.MiddleLeft }, Sub);
            else
            Label(new Rect(tx, y0 + 36, tw, 20),
                Loc.T("파일 ") + Count(i => i.Kind != ItemKind.Folder) + Loc.T("개   |   스크립트 ") + Count(IsScript) + Loc.T("   |   라이브러리 ") + Count(IsLibrary)
                + "   |   " + Size(report.TotalBytes) + Loc.T("   |   검사 ") + report.Seconds.ToString("0.00") + Loc.T("초"),
                new GUIStyle(sSmall) { alignment = TextAnchor.MiddleLeft }, Sub);
            // A fetched package: where the file came from, and whether it is the file the listing names.
            float extra = 0;
            Finding from = null;
            foreach (var f in report.PackageFindings) if (f.RuleId == "vcc.fetch.from") from = f;
            if (from != null && fetched != null && fetchPkg != null)
            {
                bool same = HasRule(report, "vcc.fetch.sha") == false && from.Title == Loc.T("목록의 해시와 같은 파일");
                // Where it came from, from what we actually did (not from display text):
                // the cache, or the listing's host in ASCII (punycode) so a look-alike name can't pass for a known site.
                string where;
                Uri u;
                if (fetched.Cached) where = Loc.T("VCC 캐시");
                else if (Uri.TryCreate(fetchPkg.Zip ?? "", UriKind.Absolute, out u)) where = u.IdnHost;
                else where = "";
                if (where.Length > 60) where = where.Substring(0, 60) + "…";
                Label(new Rect(tx, y0 + 58, tw, 20), (same ? "✓ " : "") + from.Title + (where.Length > 0 ? "   ·   " + where : ""),
                    new GUIStyle(sSmall) { alignment = TextAnchor.MiddleLeft, wordWrap = false, clipping = TextClipping.Clip }, same ? SevColor(Severity.Info) : Sub);
                extra = 22;
            }
            if (!string.IsNullOrEmpty(sub))
            {
                Label(new Rect(tx, y0 + 58 + extra, tw, 36), sub, new GUIStyle(sSub) { alignment = TextAnchor.UpperLeft }, Sub);
                extra += 42;
            }
            else extra += 4;

            // 가장 중요한 항목 몇 개 (같은 판정은 한 줄로)
            var topList = new Rect(r.x + pad, y0 + 58 + extra, r.width - pad * 2, top.yMax - (y0 + 58 + extra) - 8);
            DrawTopFindings(topList);
        }

        int CodeCount() { return Count(i => IsScript(i) || IsLibrary(i)); }

        static bool HasRule(ScanReport r, string id)
        {
            foreach (var f in r.PackageFindings) if (f.RuleId == id) return true;
            return false;
        }

        /// <summary>
        /// One summary line. In a package, one line per kind of capability (all native code is one line, whatever
        /// rule found it), rated at its worst finding; findings with no capability (Other) keep a line per title.
        /// In the repository check, one line per title.
        /// </summary>
        sealed class FindingGroup
        {
            public Severity Sev; public string Title; public bool Package;
            public int Cat = -1;   // a Category when this line is a capability, else -1
            public int Rank;
            public readonly List<string> Titles = new List<string>();     // the findings inside, worst first
            readonly List<Severity> titleSev = new List<Severity>();
            public readonly List<PackageItem> Items = new List<PackageItem>();
            public void AddTitle(string t, Severity s)
            {
                int i = Titles.IndexOf(t);
                if (i >= 0) { if (s > titleSev[i]) titleSev[i] = s; return; }
                int at = 0;
                while (at < titleSev.Count && titleSev[at] >= s) at++;
                Titles.Insert(at, t); titleSev.Insert(at, s);
            }
        }

        // What a capability is, said plainly: [0] a short noun for the headline, [1] a sentence for its line.
        static readonly Dictionary<Category, string[]> CatText = new Dictionary<Category, string[]>
        {
            { Category.AutoRun,     new[] { "가져오자마자 실행",       "가져오자마자 스스로 실행됩니다" } },
            { Category.Network,     new[] { "인터넷 통신",             "인터넷에 접속합니다" } },
            { Category.Process,     new[] { "다른 프로그램·레지스트리", "다른 프로그램이나 레지스트리를 건드립니다" } },
            { Category.Native,      new[] { "네이티브 코드",           "내용을 볼 수 없는 네이티브 코드를 씁니다" } },
            { Category.DynamicCode, new[] { "실행 중에 불러오는 코드",  "코드를 실행 중에 불러오거나 만듭니다" } },
            { Category.FileSystem,  new[] { "프로젝트 밖 파일",         "프로젝트 밖의 파일에 접근하거나 지웁니다" } },
            { Category.Obfuscation, new[] { "숨긴 데이터",             "내용을 숨기거나 알아보기 어렵게 했습니다" } },
            { Category.Credential,  new[] { "로그인 정보",             "토큰·쿠키 같은 로그인 정보에 접근합니다" } },
            { Category.Overwrite,   new[] { "덮어쓰기",                "다른 에셋이나 SDK를 덮어씁니다" } },
            { Category.Executable,  new[] { "실행 파일",               "실행 파일이나 위장한 파일이 들어 있습니다" } },
        };

        // Help to judge a capability line, without changing its rating: [0] where legitimate tools use it, [1] what should raise suspicion.
        static readonly Dictionary<Category, string[]> CatGuide = new Dictionary<Category, string[]>
        {
            { Category.AutoRun,     new[] { "메뉴 등록, 설정 초기화",                         "다른 프로그램 실행·통신·파일 삭제까지 함" } },
            { Category.Network,     new[] { "업데이트 확인, 라이선스 인증",                    "알 수 없는 주소, 디스코드 웹훅, IP 주소로 직접 접속" } },
            { Category.Process,     new[] { "라이선스 확인용 레지스트리 읽기", "cmd·PowerShell 실행, 시작 프로그램 변경" } },
            { Category.Native,      new[] { "글꼴·이미지 처리 라이브러리",      "기능과 관계없는 DLL, 비공식 배포처" } },
            { Category.DynamicCode, new[] { "다른 도구와 연동하는 리플렉션",                   "숨긴 데이터를 풀어서 코드로 불러옴" } },
            { Category.FileSystem,  new[] { "설정·캐시 저장, 사용자 폴더 위치 확인",            "브라우저·디스코드 폴더 접근, 프로젝트 밖 파일 삭제" } },
            { Category.Obfuscation, new[] { "이미지·글꼴 데이터를 코드에 넣어 둠",              "코드나 DLL을 숨겨 둠" } },
            { Category.Credential,  new[] { "VRChat SDK 자체",                              "SDK가 아닌 패키지가 토큰·쿠키에 접근" } },
            { Category.Overwrite,   new[] { "같은 패키지의 업데이트",                         "SDK나 다른 패키지의 파일을 바꿈" } },
            { Category.Executable,  new[] { "정상 패키지에서는 거의 없음",                     "확장자를 바꾼 실행 파일" } },
        };

        static string GuideText(Category c)
        {
            string[] g;
            if (!CatGuide.TryGetValue(c, out g)) return null;
            return Loc.T("정상: ") + Loc.T(g[0]) + "   ·   " + Loc.T("의심: ") + Loc.T(g[1]);
        }

        /// <summary>The lowest rating at which a file counts for a capability: the bar of the tile that shows it.</summary>
        static Severity CatMin(Category c)
        {
            foreach (var t in Tiles) if (Array.IndexOf(t.Cats, c) >= 0) return t.Min;
            return Severity.Medium;
        }

        List<FindingGroup> groups; ScanReport groupsFor; DynamicReport groupsDyn;
        List<FindingGroup> Groups()
        {
            // a run adds findings to the items, so a new run result rebuilds the groups
            if (groups != null && groupsFor == report && groupsDyn == dyn) return groups;
            groupsFor = report; groupsDyn = dyn;
            bool byCat = report.Vcc == null;
            var map = new Dictionary<string, FindingGroup>();
            var list = new List<FindingGroup>();
            // Files counted at a capability's own bar (the same as its tile below: any auto-run code counts),
            // so a line's "파일 N개" and the tile agree. A line still appears only for something worth checking.
            var low = new Dictionary<int, List<PackageItem>>();
            Action<PackageItem, Finding> add = (it, f) =>
            {
                if (f.Severity < Severity.Medium)
                {
                    if (byCat && it != null && CatText.ContainsKey(f.Category) && f.Severity >= CatMin(f.Category))
                    {
                        List<PackageItem> l;
                        if (!low.TryGetValue((int)f.Category, out l)) low[(int)f.Category] = l = new List<PackageItem>();
                        if (!l.Contains(it)) l.Add(it);
                    }
                    return;
                }
                bool cat = byCat && CatText.ContainsKey(f.Category);
                var key = cat ? "c" + (int)f.Category : (byCat ? "t" : (int)f.Severity + "t") + f.Title;
                FindingGroup g;
                if (!map.TryGetValue(key, out g))
                {
                    map[key] = g = new FindingGroup { Sev = f.Severity, Title = cat ? Loc.T(CatText[f.Category][1]) : f.Title, Cat = cat ? (int)f.Category : -1 };
                    // order within a rating: package-level checks (hash, name...), then capabilities, then the rest
                    g.Rank = cat ? 1 + (int)f.Category : (it == null ? 0 : 1000 + list.Count);
                    list.Add(g);
                }
                if (f.Severity > g.Sev) g.Sev = f.Severity;
                g.AddTitle(f.Title, f.Severity);
                if (it == null) g.Package = true;
                else if (!g.Items.Contains(it)) g.Items.Add(it);
            };
            foreach (var f in report.PackageFindings) add(null, f);
            foreach (var it in report.Items) foreach (var f in it.Findings) add(it, f);
            foreach (var g in list)
            {
                List<PackageItem> l;
                if (g.Cat >= 0 && low.TryGetValue(g.Cat, out l)) foreach (var it in l) if (!g.Items.Contains(it)) g.Items.Add(it);
            }
            list.Sort((a, b) => a.Sev != b.Sev ? b.Sev.CompareTo(a.Sev) : a.Rank.CompareTo(b.Rank));
            groups = list;
            return list;
        }

        /// <summary>"위험할 수 있는 기능: 가져오자마자 실행, 네이티브 코드 외 2가지" — what the package does, as far as it fits.</summary>
        string Headline(Severity s, string lead, GUIStyle style, float width)
        {
            var names = new List<string>();
            foreach (var g in Groups())
                if (g.Sev == s) names.Add(g.Cat >= 0 ? Loc.T(CatText[(Category)g.Cat][0]) : g.Title);
            for (int shown = names.Count; shown >= 1; shown--)
            {
                var text = lead + string.Join(Loc.T(", "), names.GetRange(0, shown).ToArray())
                         + (shown < names.Count ? Loc.T(" 외 ") + (names.Count - shown) + Loc.T("가지") : "");
                if (shown == 1 || style.CalcSize(new GUIContent(text)).x <= width) return text;
            }
            return lead;
        }

        void DrawTopFindings(Rect r)
        {
            var rows = Groups();
            if (rows.Count == 0 || r.height < 30) return;

            // A package with something to check ends with what to do next when the lines alone don't settle it.
            bool pkg = report.Vcc == null;
            string next = null;
            bool offerRun = false;
            if (NextHint())
            {
                if (dyn != null) next = Loc.T("실행해 본 결과는 왼쪽 '실행 기록'에서 볼 수 있습니다.");
                else if (CodeCount() > 0 && Sandbox.Supported)
                {
                    next = Loc.T("판단하기 어렵다면, 배포처가 공식 페이지인지 확인하고 '실행해 보기'로 확인하세요.");
                    offerRun = true;
                }
                else next = Loc.T("판단하기 어렵다면, 배포처가 공식 페이지인지 확인하세요.");
            }
            float nextH = next != null ? 48 : 0;

            // 위험 capability lines carry a second line (what is normal, what is suspicious), so they are taller.
            // 주의 lines stay one line: the sentence is enough there, and fewer lines keep 위험 easy to see.
            const float rowH = 28, guideH = 46;
            Func<FindingGroup, float> height = g => pkg && g.Cat >= 0 && g.Sev == Severity.High ? guideH : rowH;
            float room = r.height - nextH;
            int fit = 0;
            for (float used = 0; fit < rows.Count && used + height(rows[fit]) <= room; fit++) used += height(rows[fit]);
            if (fit < rows.Count)
            {
                // keep a line for "외 N건 더 보기"
                float used = 0;
                for (int k = 0; k < fit; k++) used += height(rows[k]);
                while (fit > 0 && used + rowH > room) { fit--; used -= height(rows[fit]); }
                fit = Mathf.Max(1, fit);
            }
            float y = r.y;
            for (int i = 0; i <= fit && i < rows.Count; i++)
            {
                if (i == fit)
                {
                    var more = new Rect(r.x, y, r.width, rowH);
                    Label(more, Loc.T("외 ") + (rows.Count - fit) + Loc.T("건 더 보기 →"), new GUIStyle(sSmall) { alignment = TextAnchor.MiddleCenter }, Sub);
                    if (Clicked(more)) { view = View.Flagged; tileFilter = -1; catFilter = -1; }
                    y += rowH;
                    break;
                }
                var g = rows[i];
                float h = height(g);
                var full = new Rect(r.x, y, r.width, h - 2);
                if (full.Contains(Event.current.mousePosition)) { Round(full, Hover, 4); Repaint(); }
                if (h > rowH)
                {
                    var guide = GuideText((Category)g.Cat);
                    if (guide != null)
                        Label(new Rect(r.x + 52, y + 23, r.width - 60, 18), guide,
                            new GUIStyle(sSmall) { wordWrap = false, alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip }, Sub);
                }
                var row = new Rect(r.x, y, r.width, rowH - 2);
                if (row.Contains(Event.current.mousePosition)) { Round(row, Hover, 4); Repaint(); }
                Chip(new Rect(row.x + 8, row.y + 6, 34, 16), g.Sev);
                // What it does (bold), the findings behind it (grey), then where: one file's name, or how many files.
                string where;
                if (g.Items.Count == 0) where = report.Vcc != null ? report.PackageName : Loc.T("패키지 전체");
                else if (g.Items.Count == 1 && !g.Package) where = g.Items[0].FileName;
                else where = (report.Vcc != null ? Loc.T("저장소 ") : Loc.T("파일 ")) + g.Items.Count + Loc.T("개");
                var bold = new GUIStyle(sBold) { wordWrap = false, alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip };
                var small = new GUIStyle(sSmall) { wordWrap = false, alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip };
                float whereW = Mathf.Min(row.width * 0.3f, sBody.CalcSize(new GUIContent(where)).x + 4);
                float textW = row.width - 52 - whereW - 16;
                float titleW = Mathf.Min(textW, bold.CalcSize(new GUIContent(g.Title)).x + 2);
                Label(new Rect(row.x + 52, row.y, titleW, row.height), g.Title, bold, Ink);
                if (g.Cat >= 0 && textW - titleW > 40)
                    Label(new Rect(row.x + 52 + titleW + 10, row.y, textW - titleW - 10, row.height), string.Join("  ·  ", g.Titles.ToArray()), small, Sub);
                Label(new Rect(row.xMax - whereW - 8, row.y, whereW, row.height), where, new GUIStyle(sBody) { wordWrap = false, alignment = TextAnchor.MiddleRight, clipping = TextClipping.Clip }, Sub);
                if (Clicked(full))
                {
                    // a capability line lists every file it counts (some may be below 주의), so open it on all files
                    view = g.Cat >= 0 ? View.All : View.Flagged; tileFilter = -1; catFilter = g.Cat; listScroll = Vector2.zero;
                    if (g.Items.Count > 0 && !g.Package) Select(g.Items[0]);
                    else { var pk = PkgItem(); if (pk != null) Select(pk); }
                }
                y += h;
            }

            if (next != null)
            {
                y += 8;
                Fill(new Rect(r.x + 8, y, r.width - 16, 1), Line);
                float btnW = offerRun ? 120 : 0;
                Label(new Rect(r.x + 8, y + 8, r.width - 16 - btnW - (offerRun ? 12 : 0), 32), next,
                    new GUIStyle(sSub) { wordWrap = true, alignment = TextAnchor.MiddleLeft }, Sub);
                if (offerRun)
                    using (new EditorGUI.DisabledScope(dynTask != null))
                        if (GUI.Button(new Rect(r.xMax - 8 - btnW, y + 10, btnW, 28), Loc.T("실행해 보기"), sPrimary)) StartDynamic();
            }
        }

        static bool Clicked(Rect r)
        {
            var e = Event.current;
            if (e.type == EventType.MouseDown && e.button == 0 && r.Contains(e.mousePosition)) { e.Use(); return true; }
            return false;
        }

        void Chip(Rect r, Severity s)
        {
            // 참고 is information, not a warning: a neutral grey chip, so a list full of notes doesn't look alarming.
            Round(r, s == Severity.Low ? (Dark ? Hex("#5F6670") : Hex("#8A9099")) : SevColor(s), 3);
            GUI.Label(r, SevLabel(s), sChip);
        }

        static string Size(long b)
        {
            if (b >= 1 << 20) return (b / 1048576.0).ToString("0.0") + " MB";
            if (b >= 1 << 10) return (b / 1024.0).ToString("0") + " KB";
            return b + " B";
        }

        // ───────────── Run it (dynamic analysis) ─────────────

        void StartDynamic()
        {
            if (!EditorUtility.DisplayDialog(Loc.T("격리된 곳에서 실행해 보기"),
                Loc.T("이 패키지의 스크립트와 DLL을 Windows 샌드박스(AppContainer) 안에서 실제로 실행해 봅니다.\n\n") +
                Loc.T("· 인터넷, 개인 폴더(문서·바탕화면 등), 다른 프로그램 실행은 막혀 있습니다.\n") +
                Loc.T("· 프로그램 실행·통신·파일 쓰기 같은 위험한 호출은 실제로 하지 않고 기록만 합니다.\n") +
                Loc.T("· 프로젝트에는 아무것도 가져오지 않습니다.\n\n보통 몇 초, 길어도 1분 안에 끝납니다."),
                Loc.T("실행해 보기"), Loc.T("취소"))) return;

            DynamicAnalyzer.ClearFindings(report);
            var o = new DynamicOptions
            {
                UnityData = EditorApplication.applicationContentsPath,
                RunnerSource = RunnerDir(),
                CacheDir = Path.Combine(Path.GetTempPath(), "Haetae"),
            };
            o.ExtraRefs.AddRange(ProjectRefs());
            var rep = report;
            dynProgress = Loc.T("준비 중");
            view = View.Runtime;
            runScroll = Vector2.zero;
            clearedByLanguage = false;
            dynTask = Task.Run(() => DynamicAnalyzer.Run(rep, o, s => dynProgress = s));
        }

        static string RunnerDir()
        {
            var pi = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(HaetaeWindow).Assembly);
            var root = pi != null ? pi.resolvedPath : Path.GetFullPath(Scanner.SelfPackage);
            return Path.Combine(root, "Runner~");
        }

        /// <summary>DLLs from the current project (VRChat SDK etc.). Used only so package code that depends on them can be compiled.</summary>
        static List<string> ProjectRefs()
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> add = f =>
            {
                var n = Path.GetFileName(f);
                if (n.StartsWith("Haetae", StringComparison.OrdinalIgnoreCase) || !seen.Add(n)) return;
                list.Add(Path.GetFullPath(f));
            };
            try
            {
                if (Directory.Exists("Library/ScriptAssemblies"))
                    foreach (var f in Directory.GetFiles("Library/ScriptAssemblies", "*.dll")) add(f);
                foreach (var root in new[] { "Assets", "Packages" })
                    if (Directory.Exists(root))
                        foreach (var f in Directory.GetFiles(root, "*.dll", SearchOption.AllDirectories))
                            if (f.IndexOf("~", StringComparison.Ordinal) < 0 && list.Count < 400) add(f);
            }
            catch (Exception e) { Debug.LogWarning(Loc.T("[Haetae] 프로젝트 DLL 목록을 만들지 못했습니다: ") + e.Message); }
            return list;
        }

        int RiskyEvents()
        {
            int n = 0;
            Severity s; string t;
            foreach (var e in dyn.Events) if (DynamicAnalyzer.Rate(e, out s, out t) && s >= Severity.Medium) n++;
            return n;
        }

        Severity WorstEvent()
        {
            var w = Severity.Info;
            Severity s; string t;
            if (dyn != null) foreach (var e in dyn.Events) if (DynamicAnalyzer.Rate(e, out s, out t) && s > w) w = s;
            return w;
        }

        void DrawRunning(Rect r)
        {
            var c = new Vector2(r.center.x, r.y + r.height * 0.42f);
            float t = (float)(EditorApplication.timeSinceStartup % 1.2) / 1.2f;
            Handles.color = Line;
            DrawRing(c, 44, 5, 0, 360);
            Handles.color = SevColor(Severity.Low);
            DrawRing(c, 44, 5, t * 360f, 90);
            Label(new Rect(r.x, c.y + 64, r.width, 30), Loc.T("격리된 곳에서 실행해 보는 중입니다"), sHeadline, Ink);
            Label(new Rect(r.x, c.y + 96, r.width, 20), dynProgress ?? "", new GUIStyle(sSub) { alignment = TextAnchor.MiddleCenter }, Sub);
        }

        [SerializeField] bool showAllCalls;

        void DrawRuntime(Rect r)
        {
            var pad = 24f;
            if (dyn == null)
            {
                var c = new Vector2(r.center.x, r.y + r.height * 0.36f);
                Label(new Rect(r.x + pad, c.y - 40, r.width - pad * 2, 30), Loc.T("아직 실행해 보지 않았습니다"), sHeadline, Ink);
                if (clearedByLanguage)
                    Label(new Rect(r.x + pad, c.y - 70, r.width - pad * 2, 20), Loc.T("언어를 바꾸면서 실행 결과가 지워졌습니다. 다시 실행해 보세요."), new GUIStyle(sSmall) { alignment = TextAnchor.MiddleCenter }, SevColor(Severity.Medium));
                Label(new Rect(r.x + pad * 2, c.y, r.width - pad * 4, 60),
                    Loc.T("스크립트와 DLL을 인터넷·개인 폴더·다른 프로그램 실행이 막힌 샌드박스에서 돌려 보고, 가져오자마자 무엇을 하려는지 기록합니다. ") +
                    Loc.T("숨겨 둔 코드나 암호화된 주소처럼 내용만 읽어서는 안 보이는 동작을 찾을 수 있습니다."),
                    new GUIStyle(sSub) { alignment = TextAnchor.UpperCenter }, Sub);
                if (CodeCount() > 0 && Sandbox.Supported)
                {
                    if (GUI.Button(new Rect(c.x - 80, c.y + 74, 160, 32), Loc.T("실행해 보기"), sPrimary)) StartDynamic();
                }
                else Label(new Rect(r.x, c.y + 74, r.width, 20), CodeCount() == 0 ? Loc.T("실행되는 코드가 없는 패키지입니다.") : Loc.T("Windows 10 이상에서만 쓸 수 있습니다."), new GUIStyle(sSmall) { alignment = TextAnchor.MiddleCenter }, Sub);
                return;
            }

            // Header
            var worst = WorstEvent();
            int risky = RiskyEvents();
            string headline;
            if (dyn.Error != null && dyn.Events.Count == 0) headline = Loc.T("실행해 보지 못했습니다");
            else if (worst == Severity.High) headline = Loc.T("실행해 보니 위험한 동작을 ") + risky + Loc.T("번 시도했습니다");
            else if (worst == Severity.Medium) headline = Loc.T("실행해 보니 확인이 필요한 동작이 ") + risky + Loc.T("번 있었습니다");
            else if (dyn.Entries == 0) headline = Loc.T("자동으로 실행되는 코드가 없었습니다");
            else headline = Loc.T("실행해 본 범위에서는 위험한 동작이 보이지 않았습니다");
            var hc = dyn.Error != null && dyn.Events.Count == 0 ? Sub : SevColor(worst <= Severity.Low ? Severity.Info : worst);
            Label(new Rect(r.x + pad, r.y + 16, r.width - pad * 2 - 150, 28), headline, new GUIStyle(sTitle) { fontSize = 17, wordWrap = false, clipping = TextClipping.Clip }, hc);
            var meta = Loc.T("실행 지점 ") + dyn.Entries + Loc.T("곳   ·   ") + dyn.Seconds.ToString("0.0") + Loc.T("초   ·   ") +
                       (dyn.Contained ? Loc.T("인터넷·개인 폴더·다른 프로그램 실행 차단") : Loc.T("격리 없음 (테스트)")) +
                       (dyn.Payloads > 0 ? Loc.T("   ·   숨은 DLL ") + dyn.Payloads + Loc.T("개") : "");
            Label(new Rect(r.x + pad, r.y + 46, r.width - pad * 2, 18), meta, sSmall, Sub);
            var notes = new List<string>(dyn.Notes);
            if (dyn.Error != null) notes.Insert(0, dyn.Error);
            if (notes.Count > 0) Label(new Rect(r.x + pad, r.y + 64, r.width - pad * 2, 18), string.Join("  ", notes.ToArray()), new GUIStyle(sSmall) { wordWrap = false, clipping = TextClipping.Clip }, SevColor(Severity.Medium));
            showAllCalls = GUI.Toggle(new Rect(r.xMax - pad - 130, r.y + 20, 130, 20), showAllCalls, Loc.T(" 모든 호출 보기"));
            float top = r.y + 88;
            Fill(new Rect(r.x, top, r.width, 1), Line);

            // Rows
            var rows = new List<KeyValuePair<DynEvent, float>>();
            foreach (var e in dyn.Events)
            {
                Severity s; string t;
                bool rated = DynamicAnalyzer.Rate(e, out s, out t);
                if (e.Kind == "ENTRY") rows.Add(new KeyValuePair<DynEvent, float>(e, 40));
                else if (rated) rows.Add(new KeyValuePair<DynEvent, float>(e, 44));
                else if (e.Kind == "EXC" || e.Kind == "TIMEOUT") rows.Add(new KeyValuePair<DynEvent, float>(e, 24));
                else if (showAllCalls && e.Kind == "CALL") rows.Add(new KeyValuePair<DynEvent, float>(e, 22));
            }
            float total = 0;
            foreach (var kv in rows) total += kv.Value;
            float notRunH = dyn.NotRun.Count > 0 ? 40 + 20 * dyn.NotRun.Count : 0;
            var body = new Rect(r.x, top + 1, r.width, r.yMax - top - 1);
            var content = new Rect(0, 0, body.width - 14, Mathf.Max(body.height, total + notRunH + 16));
            runScroll = GUI.BeginScrollView(body, runScroll, content);
            float y = 6;
            foreach (var kv in rows)
            {
                var row = new Rect(pad, y, content.width - pad * 2, kv.Value);
                y += kv.Value;
                if (row.yMax < runScroll.y || row.y > runScroll.y + body.height) continue;
                DrawEventRow(row, kv.Key);
            }
            if (rows.Count == 0)
            {
                Label(new Rect(0, y + 20, content.width, 20), Loc.T("기록된 동작이 없습니다."), new GUIStyle(sSub) { alignment = TextAnchor.MiddleCenter }, Sub);
                y += 60;
            }
            if (dyn.NotRun.Count > 0)
            {
                y += 12;
                Label(new Rect(pad, y, content.width - pad * 2, 20), Loc.T("실행해 보지 못한 파일 ") + dyn.NotRun.Count + Loc.T("개 — 이 파일들은 내용만 읽은 결과로 판단하세요."), sBold, Ink);
                y += 26;
                foreach (var kv in dyn.NotRun)
                {
                    Label(new Rect(pad + 8, y, content.width - pad * 2 - 8, 20), kv.Key + "   " + kv.Value, new GUIStyle(sSmall) { wordWrap = false, clipping = TextClipping.Clip }, Sub);
                    y += 20;
                }
            }
            GUI.EndScrollView();
        }

        void DrawEventRow(Rect row, DynEvent e)
        {
            Severity s; string title;
            bool rated = DynamicAnalyzer.Rate(e, out s, out title);
            var file = e.Item != null ? e.Item.FileName : "";
            if (e.Kind == "ENTRY")
            {
                Fill(new Rect(row.x, row.y + 10, row.width, 1), Faint);
                Label(new Rect(row.x, row.y + 14, row.width * 0.5f, 22), e.Phase, new GUIStyle(sBold) { wordWrap = false, clipping = TextClipping.Clip }, Ink);
                Label(new Rect(row.x + row.width * 0.5f, row.y + 14, row.width * 0.5f, 22), e.Entry, new GUIStyle(sSmall) { alignment = TextAnchor.MiddleRight, wordWrap = false, clipping = TextClipping.Clip }, Sub);
                return;
            }
            if (rated)
            {
                if (row.Contains(Event.current.mousePosition) && e.Item != null) { Round(row, Hover, 4); Repaint(); }
                Chip(new Rect(row.x + 8, row.y + 7, 34, 16), s);
                Label(new Rect(row.x + 52, row.y + 3, row.width - 52 - 180, 20), title, new GUIStyle(sBold) { wordWrap = false, clipping = TextClipping.Clip }, Ink);
                Label(new Rect(row.xMax - 176, row.y + 3, 170, 20), file, new GUIStyle(sSmall) { alignment = TextAnchor.MiddleRight, wordWrap = false, clipping = TextClipping.Clip }, Sub);
                var call = (e.Kind == "PAYLOAD" ? e.Api : ShortApi(e.Api)) + "  " + e.ArgText.Replace("\n", " ");
                Label(new Rect(row.x + 52, row.y + 22, row.width - 60, 18), call, new GUIStyle(sMono) { fontSize = 11 }, Sub);
                if (e.Item != null && Clicked(row)) { view = View.All; tileFilter = -1; catFilter = -1; Select(e.Item); }
                return;
            }
            string text;
            if (e.Kind == "EXC") text = Loc.T("여기서 오류로 멈춤 — ") + ShortApi(e.Api) + ": " + e.ArgText;
            else if (e.Kind == "TIMEOUT") text = Loc.T("3초 안에 끝나지 않아 다음으로 넘어감");
            else text = (e.Mode == "pass" ? Loc.T("통과  ") : Loc.T("가짜 응답  ")) + ShortApi(e.Api) + "  " + e.ArgText.Replace("\n", " ");
            Label(new Rect(row.x + 52, row.y, row.width - 60, row.height), text, new GUIStyle(sMono) { fontSize = 11, alignment = TextAnchor.MiddleLeft }, Sub);
        }

        /// <summary>Package-controlled text goes into the Unity console without rich-text tags or links.</summary>
        static string Plain(string s)
        {
            s = (s ?? "").Replace("<", "‹").Replace(">", "›");
            return s.Length > 500 ? s.Substring(0, 500) + "…" : s;
        }

        static string ShortApi(string api)
        {
            if (string.IsNullOrEmpty(api)) return "";
            int sep = api.IndexOf("::", StringComparison.Ordinal);
            int dot = sep > 0 ? api.LastIndexOf('.', sep) : api.LastIndexOf('.');
            var prefix = api.StartsWith("reflect:") ? Loc.T("리플렉션 ") : "";
            return prefix + (dot >= 0 ? api.Substring(dot + 1) : api.Replace("reflect:", ""));
        }

        // The package itself, shown as one row so package-level findings (package.json, deletions...) have a detail page.
        // UI only: never added to report.Items, never filtered or imported.
        const string PkgGuid = "\u0001package";
        PackageItem pkgItem; ScanReport pkgItemFor;
        PackageItem PkgItem()
        {
            if (report == null || report.PackageFindings.Count == 0) return null;
            if (report.Vcc != null)
            {
                bool worth = false;
                foreach (var f in report.PackageFindings) if (f.Severity >= Severity.Medium) worth = true;
                if (!worth) return null; // the record date is already in the footer
            }
            if (pkgItemFor != report)
            {
                pkgItemFor = report;
                var name = report.IsVpm && !string.IsNullOrEmpty(report.VpmName) ? report.VpmName : report.PackageName;
                pkgItem = new PackageItem { Guid = PkgGuid, Path = (name ?? "").Replace('/', '_'), Size = report.TotalBytes };
                pkgItem.Findings.AddRange(report.PackageFindings);
                pkgItem.Findings.Sort((a, b) => b.Severity.CompareTo(a.Severity));
            }
            return pkgItem;
        }

        // 파일 목록 + 상세
        List<PackageItem> Visible()
        {
            var list = new List<PackageItem>();
            var pk = PkgItem();
            if (pk != null && tileFilter < 0 && (catFilter < 0 || pk.Has((Category)catFilter, CatMin((Category)catFilter))) && (view == View.All || (view == View.Flagged && pk.MaxSeverity >= Severity.Medium))) list.Add(pk);
            foreach (var i in report.Items)
            {
                if (i.Kind == ItemKind.Folder) continue;
                bool ok;
                switch (view)
                {
                    case View.Flagged: ok = i.MaxSeverity >= Severity.Medium; break;
                    case View.Scripts: ok = IsScript(i); break;
                    case View.Libraries: ok = IsLibrary(i); break;
                    case View.Others: ok = !IsScript(i) && !IsLibrary(i); break;
                    default: ok = true; break;
                }
                if (ok && tileFilter >= 0) ok = Tiles[tileFilter].Match(i);
                if (ok && catFilter >= 0) ok = i.Has((Category)catFilter, CatMin((Category)catFilter));
                if (ok) list.Add(i);
            }
            list.Sort((a, b) => a.Guid == PkgGuid ? -1 : b.Guid == PkgGuid ? 1 : a.MaxSeverity != b.MaxSeverity ? b.MaxSeverity.CompareTo(a.MaxSeverity) : string.CompareOrdinal(a.Path, b.Path));
            return list;
        }

        void DrawFiles(Rect r)
        {
            var items = Visible();
            float listW = Mathf.Clamp(r.width * 0.42f, 280, 460);
            var listRect = new Rect(r.x, r.y, listW, r.height);
            var detail = new Rect(r.x + listW + 1, r.y, r.width - listW - 1, r.height);
            Fill(new Rect(listRect.xMax, r.y, 1, r.height), Line);

            // 목록 머리
            var head = new Rect(listRect.x, listRect.y, listRect.width, 34);
            string title = tileFilter >= 0 ? Loc.T(Tiles[tileFilter].Label)
                : catFilter >= 0 && CatText.ContainsKey((Category)catFilter) ? Loc.T(CatText[(Category)catFilter][0]) : NavTitle();
            Label(new Rect(head.x + 14, head.y, head.width - 120, head.height), title + "  " + items.Count, sBold, Ink);
            if ((tileFilter >= 0 || catFilter >= 0) && GUI.Button(new Rect(head.xMax - 84, head.y + 7, 72, 20), Loc.T("필터 해제"), EditorStyles.miniButton)) { tileFilter = -1; catFilter = -1; }
            Fill(new Rect(head.x, head.yMax, head.width, 1), Line);

            var body = new Rect(listRect.x, head.yMax + 1, listRect.width, listRect.height - head.height - 1);
            const float rowH = 46;
            var content = new Rect(0, 0, body.width - 14, Mathf.Max(body.height, items.Count * rowH));
            listScroll = GUI.BeginScrollView(body, listScroll, content);
            int first = Mathf.Max(0, (int)(listScroll.y / rowH));
            int last = Mathf.Min(items.Count, first + (int)(body.height / rowH) + 2);
            for (int i = first; i < last; i++) DrawRow(new Rect(0, i * rowH, content.width, rowH), items[i]);
            if (items.Count == 0) Label(new Rect(0, 30, content.width, 40), report.Vcc != null ? Loc.T("해당하는 저장소가 없습니다.") : Loc.T("해당하는 파일이 없습니다."), new GUIStyle(sSub) { alignment = TextAnchor.MiddleCenter }, Sub);
            GUI.EndScrollView();

            PackageItem sel = null;
            foreach (var i in report.Items) if (i.Guid == selectedGuid) sel = i;
            if (selectedGuid == PkgGuid) sel = PkgItem();
            if (sel == null && items.Count > 0 && Event.current.type == EventType.Layout) { sel = items[0]; Select(sel); }
            if (sel != null) DrawDetail(detail, sel);
        }

        string NavTitle()
        {
            if (report.Vcc != null) return view == View.Flagged ? Loc.T("확인할 저장소") : Loc.T("전체 저장소");
            switch (view)
            {
                case View.Flagged: return Loc.T("위험·주의 파일");
                case View.Scripts: return Loc.T("스크립트");
                case View.Libraries: return Loc.T("라이브러리");
                case View.Others: return Loc.T("그 밖의 파일");
                default: return Loc.T("전체 파일");
            }
        }

        void DrawRow(Rect r, PackageItem it)
        {
            bool sel = it.Guid == selectedGuid;
            bool off = excluded.Contains(it.Guid);
            if (sel) Fill(r, Selected);
            else if (r.Contains(Event.current.mousePosition)) { Fill(r, Hover); Repaint(); }
            Fill(new Rect(r.x, r.yMax - 1, r.width, 1), Faint);

            var toggle = new Rect(r.x + 10, r.y + 14, 18, 18);
            bool isPkg = it.Guid == PkgGuid;
            var repo = report.Vcc != null ? report.Vcc.Find(it.Guid) : null;
            if (!report.NoImport && !unityMode && !isPkg)
            {
                bool include = GUI.Toggle(toggle, !off, GUIContent.none);
                if (include == off) SetIncluded(it, include);
            }

            var icon = InternalEditorUtility.GetIconForFile(isPkg ? "p.unitypackage" : repo != null ? "index.json" : it.FileName);
            if (icon != null) GUI.DrawTexture(new Rect(r.x + 34, r.y + 14, 18, 18), icon, ScaleMode.ScaleToFit);

            var nameColor = off ? Sub : Ink;
            Label(new Rect(r.x + 58, r.y + 5, r.width - 120, 20), it.FileName, new GUIStyle(sBold) { wordWrap = false, clipping = TextClipping.Clip }, nameColor);
            var dir = isPkg ? Loc.T("패키지 전체") : repo != null ? repo.Url : it.Path.Length > it.FileName.Length ? it.Path.Substring(0, it.Path.Length - it.FileName.Length) : "";
            var top = it.Findings.Count > 0 && it.Findings[0].Severity >= Severity.Low ? it.Findings[0].Title : dir;
            Label(new Rect(r.x + 58, r.y + 24, r.width - 120, 18), top, new GUIStyle(sSmall) { wordWrap = false, clipping = TextClipping.Clip }, Sub);

            var ms = it.MaxSeverity;
            if (ms >= Severity.Low) Chip(new Rect(r.xMax - 50, r.y + 15, 38, 16), ms);

            var e = Event.current;
            if (e.type == EventType.MouseDown && e.button == 0 && r.Contains(e.mousePosition) && !toggle.Contains(e.mousePosition))
            {
                Select(it); e.Use();
            }
        }

        void Select(PackageItem it)
        {
            selectedGuid = it.Guid;
            detailScroll = Vector2.zero;
            sourceFor = null;
            GUI.FocusControl(null);
        }

        void SetIncluded(PackageItem it, bool include)
        {
            if (include) excluded.Remove(it.Guid);
            else if (!excluded.Contains(it.Guid)) excluded.Add(it.Guid);
        }

        void DrawDetail(Rect r, PackageItem it)
        {
            var pad = 20f;
            var head = new Rect(r.x + pad, r.y + 14, r.width - pad * 2, 86);
            bool isPkg = it.Guid == PkgGuid;
            var repo = report.Vcc != null ? report.Vcc.Find(it.Guid) : null;
            var icon = InternalEditorUtility.GetIconForFile(isPkg ? "p.unitypackage" : repo != null ? "index.json" : it.FileName);
            if (icon != null) GUI.DrawTexture(new Rect(head.x, head.y + 2, 32, 32), icon, ScaleMode.ScaleToFit);
            Label(new Rect(head.x + 42, head.y, head.width - 42, 22), it.FileName, new GUIStyle(sTitle) { wordWrap = false, clipping = TextClipping.Clip }, Ink);
            if (repo != null)
            {
                Label(new Rect(head.x + 42, head.y + 22, head.width - 42, 18), repo.Url, new GUIStyle(sSmall) { wordWrap = false, clipping = TextClipping.Clip }, Sub);
                Label(new Rect(head.x + 42, head.y + 40, head.width - 42, 18),
                    (repo.Official ? Loc.T("VRChat 공식 목록") : Loc.T("VPM 저장소")) + Loc.T("   ·   패키지 ") + repo.Packages + Loc.T("개   ·   버전 ") + repo.Versions + Loc.T("개"), sSmall, Sub);
            }
            else
            Label(new Rect(head.x + 42, head.y + 22, head.width - 42, 18), isPkg ? report.PackageName + (report.IsVpm && !string.IsNullOrEmpty(report.VpmVersion) ? "   ·   " + report.VpmVersion : "") : it.Path, new GUIStyle(sSmall) { wordWrap = false, clipping = TextClipping.Clip }, Sub);
            if (repo == null)
            Label(new Rect(head.x + 42, head.y + 40, head.width - 42, 18), isPkg ? Loc.T("패키지 전체에 대한 내용") : KindText(it) + "   ·   " + Size(it.Size), sSmall, Sub);
            bool off = excluded.Contains(it.Guid);
            var tg = new Rect(head.x + 40, head.y + 60, 200, 20);
            if (!report.NoImport && !unityMode && !isPkg)
            {
                bool include = GUI.Toggle(tg, !off, Loc.T(" 이 파일 가져오기"));
                if (include == off) SetIncluded(it, include);
            }

            var body = new Rect(r.x, head.yMax + 4, r.width, r.yMax - head.yMax - 4);
            Fill(new Rect(r.x + pad, body.y - 2, r.width - pad * 2, 1), Line);

            float innerW = body.width - pad * 2 - 14;
            float h = MeasureDetail(it, innerW);
            detailScroll = GUI.BeginScrollView(body, detailScroll, new Rect(0, 0, body.width - 14, h));
            float y = 12;
            if (it.Findings.Count == 0)
            {
                Label(new Rect(pad, y, innerW, 40), Loc.T("이 파일에서는 눈에 띄는 위험 신호를 찾지 못했습니다."), sSub, Sub);
                y += 40;
            }
            foreach (var f in it.Findings) { if (repo != null && f.RuleId == "vcc.packages") continue; y = DrawFinding(new Rect(pad, y, innerW, 0), f) + 10; }
            if (repo != null && repo.Latest.Count > 0) y = DrawRepoPackages(new Rect(pad, y + 6, innerW, 0), repo);

            if (it.Kind == ItemKind.Script || it.Kind == ItemKind.AssemblyDef || it.Kind == ItemKind.CompilerConfig)
            {
                y += 4;
                var tr = new Rect(pad, y, 220, 22);
                showSource = EditorGUI.Foldout(tr, showSource, showSource ? Loc.T("코드 접기") : Loc.T("코드 보기 (가져오기 전에 미리 보기)"), true);
                y += 28;
                if (showSource) y = DrawSource(new Rect(pad, y, innerW, 0), it, body.height);
            }
            GUI.EndScrollView();
        }

        float MeasureDetail(PackageItem it, float w)
        {
            float y = 12;
            if (it.Findings.Count == 0) y += 40;
            var repo = report.Vcc != null ? report.Vcc.Find(it.Guid) : null;
            foreach (var f in it.Findings) { if (repo != null && f.RuleId == "vcc.packages") continue; y += FindingHeight(f, w) + 10; }
            if (repo != null && repo.Latest.Count > 0) y += 6 + RepoPackagesHeight(repo);
            if (it.Kind == ItemKind.Script || it.Kind == ItemKind.AssemblyDef || it.Kind == ItemKind.CompilerConfig)
            {
                y += 32;
                if (showSource) { EnsureSource(it); y += sourceLines.Length * 17 + 20; }
            }
            return y + 20;
        }

        float RepoPackagesHeight(VccRepo repo) { return 50 + repo.Latest.Count * 28 + 8; }

        float DrawRepoPackages(Rect r, VccRepo repo)
        {
            float y = r.y;
            Label(new Rect(r.x, y, r.width, 22), Loc.T("올리는 패키지 ") + repo.Latest.Count + Loc.T("개"), sBold, Ink);
            y += 22;
            Label(new Rect(r.x, y, r.width, 18), Loc.T("'받아서 검사'를 누르면 최신 버전 zip을 받아 메모리에서만 검사합니다. 저장하거나 설치하지 않습니다."),
                new GUIStyle(sSmall) { wordWrap = false, clipping = TextClipping.Clip }, Sub);
            y += 28;
            var tip = Loc.T("VCC가 이미 받아 둔 파일이 있으면 인터넷에 접속하지 않고 그 파일을 읽습니다. 없으면 목록에 적힌 https 주소에서 받습니다.");
            var nameStyle = new GUIStyle(sBody) { alignment = TextAnchor.MiddleLeft, wordWrap = false, clipping = TextClipping.Clip };
            var verStyle = new GUIStyle(sSmall) { alignment = TextAnchor.MiddleRight, wordWrap = false, clipping = TextClipping.Clip };
            foreach (var p in repo.Latest)
            {
                var row = new Rect(r.x, y, r.width, 28);
                if (row.Contains(Event.current.mousePosition)) { Fill(row, Hover); Repaint(); }
                Label(new Rect(row.x + 8, row.y, row.width - 250, 28), VccAudit.Show(p.Name), nameStyle, Ink);
                Label(new Rect(row.xMax - 236, row.y, 120, 28), VccAudit.Show(p.Version), verStyle, Sub);
                using (new EditorGUI.DisabledScope(scanTask != null || dynTask != null))
                    if (GUI.Button(new Rect(row.xMax - 104, row.y + 3, 98, 22), new GUIContent(Loc.T("받아서 검사"), tip), EditorStyles.miniButton)) { StartFetch(p); GUIUtility.ExitGUI(); }
                Fill(new Rect(row.x, row.yMax - 1, row.width, 1), Faint);
                y += 28;
            }
            return y + 8;
        }

        string KindText(PackageItem it)
        {
            switch (it.Kind)
            {
                case ItemKind.Script: return it.RunsInEditor ? Loc.T("C# 스크립트 · 에디터에서 실행") : Loc.T("C# 스크립트");
                case ItemKind.ManagedDll: return Loc.T(".NET 라이브러리");
                case ItemKind.NativeBinary: return Loc.T("네이티브 라이브러리");
                case ItemKind.Executable: return Loc.T("실행 파일");
                case ItemKind.AssemblyDef: return Loc.T("어셈블리 정의");
                case ItemKind.CompilerConfig: return Loc.T("컴파일러 설정");
                case ItemKind.NestedPackage: return Loc.T("패키지 안의 패키지");
                default: return Loc.T("에셋");
            }
        }

        float FindingHeight(Finding f, float w)
        {
            float h = 30;
            if (!string.IsNullOrEmpty(f.Detail)) h += sBody.CalcHeight(new GUIContent(f.Detail), w - 28) + 4;
            if (!string.IsNullOrEmpty(f.Snippet)) h += 30;
            return h + 8;
        }

        float DrawFinding(Rect r, Finding f)
        {
            float h = FindingHeight(f, r.width);
            var card = new Rect(r.x, r.y, r.width, h);
            Round(card, Faint, 6);
            Round(new Rect(card.x, card.y, 4, card.height), SevColor(f.Severity), 2);
            Chip(new Rect(card.x + 14, card.y + 10, 34, 16), f.Severity);
            var where = f.Line > 0 ? f.Line + Loc.T("번째 줄") + (f.MoreLines.Count > 0 ? Loc.T(" 외 ") + f.MoreLines.Count + Loc.T("곳") : "") : "";
            Label(new Rect(card.x + 56, card.y + 7, card.width - 160, 22), f.Title, new GUIStyle(sBold) { wordWrap = false, clipping = TextClipping.Clip }, Ink);
            Label(new Rect(card.xMax - 120, card.y + 7, 108, 22), where, new GUIStyle(sSmall) { alignment = TextAnchor.MiddleRight }, Sub);
            float y = card.y + 32;
            if (!string.IsNullOrEmpty(f.Detail))
            {
                float dh = sBody.CalcHeight(new GUIContent(f.Detail), card.width - 28);
                Label(new Rect(card.x + 14, y, card.width - 28, dh), f.Detail, sBody, Sub);
                y += dh + 4;
            }
            if (!string.IsNullOrEmpty(f.Snippet))
            {
                var sr = new Rect(card.x + 14, y + 2, card.width - 28, 22);
                Round(sr, Bg, 4);
                var snippetRect = new Rect(sr.x + 8, sr.y + 2, sr.width - 16, sr.height - 4);
                Label(snippetRect, f.Snippet, sMono, Ink);
                if (f.Line > 0 && Clicked(sr)) { showSource = true; detailScroll.y = 0; }
            }
            return card.yMax;
        }

        void EnsureSource(PackageItem it)
        {
            if (sourceFor == it.Guid && sourceLines != null) return;
            sourceFor = it.Guid;
            var text = it.Content != null ? ScriptAnalyzer.Decode(it.Content) : "";
            if (!it.ContentComplete) text += Loc.T("\n… (파일이 너무 커서 앞부분만 표시)");
            sourceLines = text.Replace("\r\n", "\n").Replace('\t', ' ').Split('\n');
            flaggedLines = new HashSet<int>();
            foreach (var f in it.Findings)
            {
                if (f.Line > 0) flaggedLines.Add(f.Line);
                foreach (var l in f.MoreLines) flaggedLines.Add(l);
            }
        }

        float DrawSource(Rect r, PackageItem it, float viewH)
        {
            EnsureSource(it);
            const float lh = 17;
            var box = new Rect(r.x, r.y, r.width, sourceLines.Length * lh + 12);
            Round(box, Faint, 6);
            int first = Mathf.Max(0, (int)((detailScroll.y - r.y) / lh) - 2);
            int last = Mathf.Min(sourceLines.Length, first + (int)(viewH / lh) + 4);
            var num = new GUIStyle(sMono) { alignment = TextAnchor.MiddleRight };
            for (int i = first; i < last; i++)
            {
                var lr = new Rect(box.x, box.y + 6 + i * lh, box.width, lh);
                if (flaggedLines.Contains(i + 1)) Fill(lr, new Color(SevColor(Severity.High).r, SevColor(Severity.High).g, SevColor(Severity.High).b, Dark ? 0.22f : 0.12f));
                Label(new Rect(lr.x, lr.y, 40, lh), (i + 1).ToString(), num, Sub);
                var line = sourceLines[i];
                if (line.Length > 400) line = line.Substring(0, 400) + " …";
                Label(new Rect(lr.x + 52, lr.y, lr.width - 60, lh), line, sMono, Ink);
            }
            return box.yMax + 8;
        }

        // 아래 버튼 줄
        void DrawFooter(Rect r)
        {
            if (report.Vcc != null)
            {
                float vy = r.y + (r.height - 30) / 2;
                var seenAt = report.Vcc.SeenAt;
                var text = seenAt.HasValue ? Loc.T("기준 목록: ") + seenAt.Value.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                                           : Loc.T("아직 기준으로 삼은 목록이 없습니다.");
                var remember = new Rect(r.xMax - 196, vy, 176, 30);
                Label(new Rect(r.x + 20, vy, remember.x - 108 - r.x, 30), text, new GUIStyle(sBody) { alignment = TextAnchor.MiddleLeft, wordWrap = false, clipping = TextClipping.Clip }, Sub);
                if (GUI.Button(new Rect(remember.x - 88, vy, 78, 30), Loc.T("닫기"), sButton)) Close();
                using (new EditorGUI.DisabledScope(report.Items.Count == 0))
                    if (GUI.Button(remember, new GUIContent(Loc.T("지금 목록을 기준으로 삼기"), Loc.T("다음 점검 때 이 목록과 비교해서, 새로 올라오거나 바뀐 버전을 알려 드립니다.")), sPrimary)) RememberVcc();
                return;
            }
            if (unityMode)
            {
                float uy = r.y + (r.height - 30) / 2;
                bool open = unityImport != null;
                var cancelRect = new Rect(r.xMax - 196, uy, 176, 30);
                var closeR = new Rect(cancelRect.x - 88, uy, 78, 30);
                Label(new Rect(r.x + 20, uy, (open ? closeR.x : r.xMax - 98) - r.x - 30, 30),
                    open ? Loc.T("Unity 가져오기 창에 열린 패키지입니다. 가져오기는 그 창에서 계속하거나 취소합니다.") : Loc.T("Unity 가져오기 창이 닫혔습니다."),
                    new GUIStyle(sBody) { alignment = TextAnchor.MiddleLeft, wordWrap = false, clipping = TextClipping.Clip }, Sub);
                if (!open) { if (GUI.Button(new Rect(r.xMax - 98, uy, 78, 30), Loc.T("닫기"), sButton)) Close(); return; }
                if (GUI.Button(closeR, Loc.T("닫기"), sButton)) Close();
                var old = GUI.backgroundColor;
                if (report.Overall == Severity.High) GUI.backgroundColor = SevColor(Severity.High);
                if (GUI.Button(cancelRect, Loc.T("Unity 가져오기 취소"), sPrimary)) { ImportWatch.Cancel(unityImport); unityImport = null; GUI.backgroundColor = old; GUIUtility.ExitGUI(); }
                GUI.backgroundColor = old;
                return;
            }
            if (report.IsVpm)
            {
                float vy = r.y + (r.height - 30) / 2;
                var name = string.IsNullOrEmpty(report.VpmName) ? "" : report.VpmName + (string.IsNullOrEmpty(report.VpmVersion) ? "" : " " + report.VpmVersion) + "   ·   ";
                float bw = fromVcc ? 168 : 78;
                Label(new Rect(r.x + 20, vy, r.width - bw - 62, 30), name + (fromVcc ? Loc.T("여기서는 설치하지 않습니다. 설치는 VCC에서 하세요.") : Loc.T("VPM 패키지는 여기서 설치하지 않습니다. 결과를 확인한 뒤 VCC에서 추가하세요.")),
                    new GUIStyle(sBody) { alignment = TextAnchor.MiddleLeft, wordWrap = false, clipping = TextClipping.Clip }, Sub);
                if (fromVcc)
                {
                    using (new EditorGUI.DisabledScope(dynTask != null))
                        if (GUI.Button(new Rect(r.xMax - bw - 20, vy, bw, 30), Loc.T("← 저장소 점검으로"), sPrimary)) { BackToVcc(); GUIUtility.ExitGUI(); }
                }
                else if (GUI.Button(new Rect(r.xMax - 98, vy, 78, 30), Loc.T("닫기"), sButton)) Close();
                return;
            }
            int total = Count(i => i.Kind != ItemKind.Folder);
            int off = Count(i => i.Kind != ItemKind.Folder && excluded.Contains(i.Guid));
            var risky = new List<PackageItem>();
            foreach (var i in report.Items) if (i.MaxSeverity == Severity.High && !excluded.Contains(i.Guid)) risky.Add(i);

            float y = r.y + (r.height - 30) / 2;
            string info = Loc.T("가져올 파일 ") + (total - off) + " / " + total + (off > 0 ? "   ·   " + off + Loc.T("개 제외") : "");
            Label(new Rect(r.x + 20, y, 260, 30), info, new GUIStyle(sBody) { alignment = TextAnchor.MiddleLeft, wordWrap = false }, Sub);
            float x = r.x + 20 + 220;
            if (risky.Count > 0 && GUI.Button(new Rect(x, y, 170, 30), Loc.T("위험 파일 ") + risky.Count + Loc.T("개 빼기"), sButton))
                foreach (var i in risky) SetIncluded(i, false);
            else if (risky.Count == 0 && off > 0 && GUI.Button(new Rect(x, y, 110, 30), Loc.T("모두 포함"), sButton))
                excluded.Clear();

            bool nothing = total - off <= 0 || report.Items.Count == 0;
            var importRect = new Rect(r.xMax - 196, y, 176, 30);
            var closeRect = new Rect(importRect.x - 88, y, 78, 30);
            if (GUI.Button(closeRect, Loc.T("닫기"), sButton)) Close();
            using (new EditorGUI.DisabledScope(nothing))
            {
                var old = GUI.backgroundColor;
                GUI.backgroundColor = risky.Count > 0 ? SevColor(Severity.High) : SevColor(Severity.Info);
                if (GUI.Button(importRect, off > 0 ? Loc.T("선택한 파일 가져오기") : Loc.T("가져오기"), sPrimary)) DoImport(risky);
                GUI.backgroundColor = old;
            }
        }

        void RememberVcc()
        {
            if (report.Overall == Severity.High && !EditorUtility.DisplayDialog(Loc.T("지금 목록을 기준으로 삼기"),
                    Loc.T("위험 항목이 남아 있습니다. 이 목록을 기준으로 삼으면, 지금 보이는 '바뀐 점'은 다음 점검부터 다시 알리지 않습니다.\n\n위험 항목을 모두 확인했나요?"),
                    Loc.T("그래도 기준으로 삼기"), Loc.T("취소")))
                return;
            try { VccAudit.Remember(report, VccAudit.DefaultSeenFile()); }
            catch (Exception e)
            {
                EditorUtility.DisplayDialog(Loc.T("지금 목록을 기준으로 삼기"), Loc.T("저장하지 못했습니다: ") + e.Message, Loc.T("닫기"));
                return;
            }
            RestartAudit();
            GUIUtility.ExitGUI();
        }

        void DoImport(List<PackageItem> risky)
        {
            if (risky.Count > 0)
            {
                var names = new List<string>();
                for (int i = 0; i < risky.Count && i < 6; i++) names.Add("· " + risky[i].FileName + " — " + risky[i].Findings[0].Title);
                if (risky.Count > 6) names.Add(Loc.T("· 외 ") + (risky.Count - 6) + Loc.T("개"));
                if (!EditorUtility.DisplayDialog(Loc.T("위험 항목을 포함해 가져올까요?"),
                        Loc.T("아래 파일은 가져오는 즉시 내 PC에서 실행될 수 있습니다.\n\n") + string.Join("\n", names.ToArray())
                        + Loc.T("\n\n출처를 믿을 수 있을 때만 계속하세요."), Loc.T("그래도 가져오기"), Loc.T("돌아가기")))
                    return;
            }

            string path = packagePath;
            // 구조 속임수가 있으면 검사기가 읽은 형태 그대로 다시 써서 가져온다(Unity가 검사하지 않은 내용을 꺼내지 못하게).
            bool odd = report.PackageFindings.Exists(f => f.RuleId == "pkg.structure");
            if (excluded.Count > 0 || odd)
            {
                Directory.CreateDirectory("Temp/Haetae");
                path = Path.GetFullPath(Path.Combine("Temp/Haetae", Path.GetFileNameWithoutExtension(packagePath) + Loc.T(" (선택).unitypackage")));
                try { PackageFilter.Write(packagePath, path, new HashSet<string>(excluded)); }
                catch (Exception e)
                {
                    EditorUtility.DisplayDialog("Haetae", Loc.T("선택한 파일로 새 패키지를 만들지 못했습니다.\n") + e.Message, Loc.T("확인"));
                    return;
                }
            }
            Entry.ImportingThroughChecker = path;
            AssetDatabase.ImportPackage(path, true);
            Close();
        }
    }
}

