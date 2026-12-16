using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Haetae
{
    /// <summary>VPM package.json에서 설치 과정에 영향을 주는 항목을 살핀다.</summary>
    public static class VpmManifest
    {
        internal static readonly Regex NameRx = new Regex(@"^[a-z0-9][a-z0-9._-]{0,213}$", RegexOptions.CultureInvariant);
        internal static readonly Regex VersionRx = new Regex(@"^[\s<>=~^*xX|.0-9a-zA-Z+-]*$", RegexOptions.CultureInvariant);

        public static List<Finding> Check(byte[] manifest, string root, ScanReport report)
        {
            var found = new List<Finding>();
            Dictionary<string, object> pkg = null;
            if (manifest == null)
                found.Add(F("vpm.nomanifest", Severity.Medium, Category.Other, Loc.T("VPM 패키지 정보(package.json)가 없음"),
                    Loc.T("VCC용 패키지라면 맨 위에 package.json이 있어야 합니다. 다른 용도의 zip일 수 있습니다.")));
            else
            {
                try { pkg = Json.Parse(Encoding.UTF8.GetString(manifest)) as Dictionary<string, object>; }
                catch (Exception e) { found.Add(F("vpm.badjson", Severity.Medium, Category.Other, Loc.T("package.json을 읽지 못함"), e.Message)); }
            }

            string name = pkg != null ? Str(pkg, "name") : null;
            report.VpmName = name;
            report.VpmVersion = pkg != null ? Str(pkg, "version") : null;
            report.VpmDisplayName = pkg != null ? Str(pkg, "displayName") : null;

            // 설치 위치(Packages/이름)를 채운다. 이상한 이름은 그대로 넣어서 경로 검사가 잡게 한다.
            string folder = string.IsNullOrEmpty(name) ? "(no-name)" : name;
            foreach (var it in report.Items)
                if (it.Path != null) it.Path = it.Path.Replace(VpmReader.NamePlaceholder, folder);

            if (pkg == null) return found;

            if (string.IsNullOrEmpty(name))
                found.Add(F("vpm.badname", Severity.Medium, Category.Other, Loc.T("패키지 이름이 없음"), Loc.T("package.json에 name이 없습니다.")));
            else if (!NameRx.IsMatch(name))
                found.Add(F("vpm.badname", Severity.High, Category.Overwrite, Loc.T("설치 폴더 이름이 이상함"),
                    Loc.T("패키지 이름 '") + name + Loc.T("'은(는) 정상적인 형식(com.회사.이름)이 아닙니다. 이 이름이 그대로 설치 폴더가 되므로, Packages 밖이나 다른 패키지 폴더에 파일을 쓰려는 것일 수 있습니다.")));
            else if (IsOfficialName(name))
                found.Add(F("vpm.officialname", Severity.High, Category.Overwrite, Loc.T("공식 패키지 이름을 씀"),
                    Loc.T("이름이 '") + name + Loc.T("'입니다. 설치하면 같은 이름의 공식 패키지(VRChat SDK·Unity·이 검사 도구)를 대신하게 됩니다. VRChat·Unity 공식 저장소(이 검사 도구는 haetae.rerac.dev)에서 직접 받은 것이 아니라면 사칭입니다.")));

            // 의존성
            var deps = new List<string>();
            var oddDeps = new List<string>();
            foreach (var key in new[] { "vpmDependencies", "dependencies" })
            {
                var d = Obj(pkg, key);
                if (d == null) continue;
                foreach (var kv in d)
                {
                    var v = kv.Value as string ?? "";
                    deps.Add("· " + kv.Key + " " + v);
                    if (!VersionRx.IsMatch(v)) oddDeps.Add("· " + kv.Key + ": " + v);
                }
            }
            if (oddDeps.Count > 0)
                found.Add(F("vpm.urldep", Severity.Medium, Category.Network, Loc.T("버전 대신 주소가 적힌 의존성"),
                    Loc.T("다른 패키지를 버전이 아니라 주소·경로로 가리킵니다. 이 검사 도구가 보지 못한 코드가 함께 설치될 수 있습니다.\n") + Join(oddDeps)));
            if (deps.Count > 0)
                found.Add(F("vpm.deps", Severity.Info, Category.Other, Loc.T("함께 설치되는 패키지 ") + deps.Count + Loc.T("개"),
                    Loc.T("VCC가 아래 패키지도 함께 설치합니다. 그 패키지들은 따로 검사해 보세요.\n") + Join(deps)));

            // legacyFolders / legacyFiles: 설치할 때 VCC가 프로젝트에서 지운다. GUID로도 찾기 때문에 옮긴 폴더도 지워진다.
            var legacy = new List<string>();
            bool bad = false;
            foreach (var key in new[] { "legacyFolders", "legacyFiles" })
            {
                var d = Obj(pkg, key);
                if (d == null) continue;
                foreach (var kv in d)
                {
                    var p = kv.Key.Replace('\\', '/').Trim();
                    var guid = (kv.Value as string ?? "").Trim().ToLowerInvariant();
                    legacy.Add("· " + p + (guid.Length > 0 ? "  (GUID " + guid + ")" : ""));
                    if (LegacyDanger(p)) bad = true;
                    report.VpmLegacy.Add(new KeyValuePair<string, string>(p, guid));
                }
            }
            if (legacy.Count > 0)
                found.Add(F("vpm.legacy", bad ? Severity.High : Severity.Medium, Category.FileSystem,
                    bad ? Loc.T("설치할 때 중요한 폴더를 지우도록 되어 있음") : Loc.T("설치할 때 프로젝트의 파일·폴더를 지움"),
                    Loc.T("VCC는 설치하면서 아래 항목을 프로젝트에서 지웁니다(legacyFolders/legacyFiles). 예전 .unitypackage 버전을 치우는 정상 용도가 많지만, 지워지는 것이 이 패키지의 옛 파일이 맞는지 확인하세요. 적힌 GUID와 같은 파일은 다른 곳으로 옮겼어도 지워집니다.\n") + Join(legacy)));

            var lp = Arr(pkg, "legacyPackages");
            if (lp != null && lp.Count > 0)
            {
                var names = new List<string>();
                foreach (var o in lp) names.Add("· " + o);
                found.Add(F("vpm.legacypkg", Severity.Medium, Category.FileSystem, Loc.T("설치할 때 다른 패키지를 지움"),
                    Loc.T("VCC가 설치하면서 아래 패키지를 프로젝트에서 제거합니다(legacyPackages).\n") + Join(names)));
            }
            return found;
        }

        /// <summary>Haetae's own VPM listing: the only one that may carry Haetae's name.</summary>
        public const string HaetaeListing = "https://haetae.rerac.dev/index.json";

        /// <summary>Haetae's name, and the one it had before (copies from the repository may still use it; no listing may carry it).</summary>
        public static bool IsHaetaeName(string name) => name == "dev.rerac.haetae" || name == "com.haetae.editor";

        /// <summary>A name only its owner's listing may carry: VRChat's and Unity's packages, and Haetae itself.</summary>
        public static bool IsOfficialName(string name)
        {
            return name.StartsWith("com.vrchat.", StringComparison.Ordinal) || name.StartsWith("com.unity.", StringComparison.Ordinal) || IsHaetaeName(name);
        }

        /// <summary>
        /// Whether this listing is the one that owns this protected name: VRChat's (the caller says whether it is) for
        /// com.vrchat.* and com.unity.*, Haetae's own listing (exactly that https address) for dev.rerac.haetae.
        /// </summary>
        public static bool ListingOwnsName(string listingUrl, bool vrchatOfficialListing, string name)
        {
            if (name == "com.haetae.editor") return false;
            if (name == "dev.rerac.haetae") return string.Equals((listingUrl ?? "").Trim(), HaetaeListing, StringComparison.OrdinalIgnoreCase);
            return vrchatOfficialListing;
        }

        internal static bool LegacyDanger(string p)
        {
            if (p.Length == 0 || p.Contains("..") || p.StartsWith("/") || p.Contains(":") || p.StartsWith("~")) return true;
            var t = p.TrimEnd('/');
            if (t.Equals("Assets", StringComparison.OrdinalIgnoreCase) || t.Equals("Packages", StringComparison.OrdinalIgnoreCase)) return true;
            string[] guarded = { "Assets/VRCSDK", "Assets/Udon", "Assets/UdonSharp", "Packages/", "ProjectSettings", "Library", "UserSettings" };
            foreach (var g in guarded) if (t.StartsWith(g, StringComparison.OrdinalIgnoreCase)) return true;
            if (t.IndexOf('/') < 0) return false; // a single file or folder name at the project root (the guarded ones are above)
            return !t.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>프로젝트와 비교: legacy GUID가 실제로 가리키는 곳. (Unity API를 쓰는 쪽에서 부른다)</summary>
        public static void ApplyProject(ScanReport report, IProjectContext project)
        {
            if (report.VpmLegacy.Count == 0) return;
            var lines = new List<string>();
            bool moved = false;
            foreach (var kv in report.VpmLegacy)
            {
                var actual = string.IsNullOrEmpty(kv.Value) ? null : project.PathForGuid(kv.Value);
                bool exists = actual != null || project.FileExists(kv.Key);
                if (!exists) continue;
                if (actual != null && !actual.Replace('\\', '/').TrimEnd('/').Equals(kv.Key.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                {
                    moved = true;
                    lines.Add("· " + actual + Loc.T("  ← 적힌 경로는 ") + kv.Key);
                }
                else lines.Add("· " + (actual ?? kv.Key));
            }
            if (lines.Count == 0) return;
            report.PackageFindings.Add(F("vpm.legacy.here", moved ? Severity.High : Severity.Medium, Category.FileSystem,
                moved ? Loc.T("설치하면 적힌 곳과 다른 위치의 폴더가 지워짐") : Loc.T("설치하면 이 프로젝트에서 지워지는 것"),
                (moved ? Loc.T("적힌 경로와 다른 곳에 있는 폴더가 GUID로 찾아져 지워집니다. 내가 직접 만든 폴더가 아닌지 꼭 확인하세요.\n")
                       : Loc.T("지금 이 프로젝트에 있는 아래 항목이 설치할 때 지워집니다.\n")) + Join(lines)));
        }

        static Finding F(string id, Severity s, Category c, string title, string detail)
        {
            return new Finding { RuleId = id, Severity = s, Category = c, Title = title, Detail = detail };
        }
        static string Join(List<string> l)
        {
            var shown = l.Count > 12 ? l.GetRange(0, 12) : l;
            return string.Join("\n", shown.ToArray()) + (l.Count > 12 ? Loc.T("\n· 외 ") + (l.Count - 12) + Loc.T("개") : "");
        }
        static string Str(Dictionary<string, object> o, string k) { object v; return o.TryGetValue(k, out v) ? v as string : null; }
        static Dictionary<string, object> Obj(Dictionary<string, object> o, string k) { object v; return o.TryGetValue(k, out v) ? v as Dictionary<string, object> : null; }
        static List<object> Arr(Dictionary<string, object> o, string k) { object v; return o.TryGetValue(k, out v) ? v as List<object> : null; }
    }

    /// <summary>작은 JSON 파서. 깊이·길이를 제한한다.</summary>
    static class Json
    {
        public static object Parse(string s)
        {
            int i = 0;
            if (s.Length > 0 && s[0] == '﻿') i = 1;
            var v = Value(s, ref i, 0);
            Ws(s, ref i);
            if (i != s.Length) throw new FormatException(Loc.T("JSON 뒤에 남는 글자가 있습니다."));
            return v;
        }

        static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

        static object Value(string s, ref int i, int depth)
        {
            if (depth > 64) throw new FormatException(Loc.T("JSON이 너무 깊습니다."));
            Ws(s, ref i);
            if (i >= s.Length) throw new FormatException(Loc.T("JSON이 중간에 끝났습니다."));
            char c = s[i];
            if (c == '{')
            {
                var o = new Dictionary<string, object>();
                i++; Ws(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return o; }
                while (true)
                {
                    Ws(s, ref i);
                    var k = String(s, ref i);
                    Ws(s, ref i); Expect(s, ref i, ':');
                    o[k] = Value(s, ref i, depth + 1);
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    Expect(s, ref i, '}'); return o;
                }
            }
            if (c == '[')
            {
                var a = new List<object>();
                i++; Ws(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return a; }
                while (true)
                {
                    a.Add(Value(s, ref i, depth + 1));
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    Expect(s, ref i, ']'); return a;
                }
            }
            if (c == '"') return String(s, ref i);
            if (Lit(s, ref i, "true")) return true;
            if (Lit(s, ref i, "false")) return false;
            if (Lit(s, ref i, "null")) return null;
            int st = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            double d;
            if (i == st || !double.TryParse(s.Substring(st, i - st), NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                throw new FormatException(Loc.T("JSON 형식이 잘못되었습니다."));
            return d;
        }

        static bool Lit(string s, ref int i, string w)
        {
            if (string.CompareOrdinal(s, i, w, 0, w.Length) != 0) return false;
            i += w.Length; return true;
        }

        static void Expect(string s, ref int i, char c)
        {
            if (i >= s.Length || s[i] != c) throw new FormatException(Loc.T("JSON 형식이 잘못되었습니다."));
            i++;
        }

        static string String(string s, ref int i)
        {
            Expect(s, ref i, '"');
            var sb = new StringBuilder();
            while (true)
            {
                if (i >= s.Length) throw new FormatException(Loc.T("JSON이 중간에 끝났습니다."));
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) throw new FormatException(Loc.T("JSON이 중간에 끝났습니다."));
                char e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new FormatException(Loc.T("JSON 형식이 잘못되었습니다."));
                        sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture)); i += 4; break;
                    default: sb.Append(e); break;
                }
            }
        }
    }
}
