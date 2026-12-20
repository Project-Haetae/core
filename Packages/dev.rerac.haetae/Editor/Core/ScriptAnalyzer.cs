using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Haetae
{
    public static class ScriptAnalyzer
    {
        static readonly Regex Base64Blob = new Regex(@"^[A-Za-z0-9+/\s]{300,}={0,2}$", RegexOptions.Compiled);
        static readonly Regex ByteArray = new Regex(@"new\s+(s?byte|int|char)\s*\[\s*\d*\s*\]\s*\{", RegexOptions.Compiled);

        public static string Decode(byte[] bytes)
        {
            if (bytes == null) return "";
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            int off = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            return Encoding.UTF8.GetString(bytes, off, bytes.Length - off);
        }

        public static void Analyze(PackageItem item)
        {
            var st = new SourceText(Decode(item.Content));

            item.RunsInEditor = item.Path.IndexOf("/Editor/", StringComparison.OrdinalIgnoreCase) >= 0
                                || st.Code.Contains("UnityEditor");

            foreach (var rule in Rules.Code)
            {
                foreach (Match m in rule.Pattern.Matches(st.Code))
                {
                    int line = st.LineOf(m.Index);
                    Report.Add(item, rule, line, st.LineText(line));
                }
                if (st.Normalized != null) // 식별자에 \u 이스케이프를 쓴 코드
                    foreach (Match m in rule.Pattern.Matches(st.Normalized))
                    {
                        int line = st.LineOf(st.MapIndex(m.Index));
                        Report.Add(item, rule, line, st.LineText(line));
                    }
            }

            var urls = new List<string>();
            foreach (var lit in WithJoined(st))
            {
                int line = st.LineOf(lit.Index);
                foreach (var rule in Rules.Strings)
                {
                    var m = rule.Pattern.Match(lit.Value);
                    if (!m.Success) continue;
                    if (rule.Id == "str.url") { if (!urls.Contains(m.Value)) urls.Add(m.Value); continue; }
                    Report.Add(item, rule, line, st.LineText(line));
                }
                if (lit.Value.Length >= 300 && Base64Blob.IsMatch(lit.Value))
                    Report.Add(item, "obf.blob", Severity.Medium, Category.Obfuscation, Loc.T("긴 Base64 데이터"),
                        Loc.T("문자열 안에 ") + lit.Value.Length + Loc.T("자짜리 인코딩된 데이터가 들어 있습니다. 숨긴 파일이나 코드일 수 있습니다."), line, Short(st.LineText(line)));
            }
            if (urls.Count > 0) Report.AddUrls(item, urls);
            CheckBidi(item, st);

            foreach (Match m in ByteArray.Matches(st.Code))
            {
                int close = st.Code.IndexOf('}', m.Index + m.Length);
                if (close < 0) continue;
                int commas = 0;
                for (int i = m.Index + m.Length; i < close; i++) if (st.Code[i] == ',') commas++;
                if (commas < 400) continue;
                int line = st.LineOf(m.Index);
                Report.Add(item, "obf.bytearray", Severity.Medium, Category.Obfuscation, Loc.T("코드에 박힌 큰 바이너리"),
                    Loc.T("숫자 ") + (commas + 1) + Loc.T("개짜리 배열이 들어 있습니다. 파일을 코드 속에 숨긴 것일 수 있습니다."), line, Short(st.LineText(line)));
            }

            // 영상 플레이어(VizVid, YamaStream 등)는 에디터 미리보기용으로 yt-dlp를 내려받아 실행한다.
            // 등급은 그대로 두고, 무엇을 확인하면 되는지만 덧붙인다. (문자열만 넣으면 낮아지는 우회로를 만들지 않기 위해)
            if (item.Findings.Exists(f => f.RuleId == "proc.start")
                && (st.Original.IndexOf("yt-dlp", StringComparison.OrdinalIgnoreCase) >= 0 || st.Original.IndexOf("youtube-dl", StringComparison.OrdinalIgnoreCase) >= 0))
                Report.Add(item, "hint.ytdlp", Severity.Info, Category.Process, Loc.T("yt-dlp 실행 코드로 보임"),
                    Loc.T("영상 플레이어가 에디터 미리보기를 위해 yt-dlp를 내려받아 실행하는 흔한 패턴입니다. 내려받는 주소가 공식 저장소(github.com/yt-dlp)인지, 실행하는 파일이 yt-dlp뿐인지 확인하세요."), 0, null);

            int longest = st.LongestLine;
            if (longest > 3000)
                Report.Add(item, "obf.longline", Severity.Low, Category.Obfuscation, Loc.T("비정상적으로 긴 줄"),
                    Loc.T("한 줄이 ") + longest + Loc.T("자입니다. 사람이 읽기 어렵게 압축·난독화한 코드일 수 있습니다."), 0, null);
        }

        static string Short(string s) { return s.Length > 120 ? s.Substring(0, 117) + "..." : s; }

        static readonly Regex JoinSep = new Regex(@"^\s*[+,]\s*$", RegexOptions.Compiled);
        static readonly Regex ReverseCall = new Regex(@"^\s*\.\s*Reverse\s*\(", RegexOptions.Compiled);

        /// <summary>
        /// 문자열 상수(글자 하나짜리는 빼고)와, 상수끼리 이어 붙인 값.
        /// 이어 붙이는 것: "pow" + "ershell", string.Concat("pow", "ershell"), string.Join("", "c", "md"),
        /// new[] { 'c', 'm', 'd' }처럼 + 나 , 로만 떨어진 상수들. "llehsrewop".Reverse()는 뒤집은 값도 본다.
        /// 계산으로 만드는 문자열은 정적 분석으로 알 수 없다(실행해 보기가 보완한다).
        /// </summary>
        static List<StringLiteral> WithJoined(SourceText st)
        {
            var lits = st.Strings;
            var all = new List<StringLiteral>();
            foreach (var l in lits)
            {
                if (!l.IsChar) all.Add(l);
                if (l.End < st.Code.Length && ReverseCall.IsMatch(st.Code.Substring(l.End, Math.Min(40, st.Code.Length - l.End))))
                {
                    var a = l.Value.ToCharArray(); Array.Reverse(a);
                    all.Add(new StringLiteral { Index = l.Index, End = l.End, Value = new string(a) });
                }
            }
            int k = 0;
            while (k < lits.Count)
            {
                int j = k;
                var sb = new StringBuilder(lits[k].Value);
                while (j + 1 < lits.Count && sb.Length < 65536)
                {
                    int from = lits[j].End, to = lits[j + 1].Index;
                    if (to <= from || to - from > 200 || !JoinSep.IsMatch(st.Code.Substring(from, to - from))) break;
                    j++;
                    sb.Append(lits[j].Value);
                }
                if (j > k) all.Add(new StringLiteral { Index = lits[k].Index, End = lits[j].End, Value = sb.ToString() });
                k = j + 1;
            }
            return all;
        }

        static readonly char[] Bidi = { '\u202A', '\u202B', '\u202C', '\u202D', '\u202E', '\u2066', '\u2067', '\u2068', '\u2069' };

        /// <summary>
        /// 코드·주석 속의 방향 제어 문자(Trojan Source): 화면에 보이는 순서와 컴파일러가 읽는 순서를 다르게 만든다.
        /// 문자열 안(아랍어·히브리어 번역 등)은 정상일 수 있어 빼고 본다.
        /// </summary>
        static void CheckBidi(PackageItem item, SourceText st)
        {
            var src = st.Original;
            int at = src.IndexOfAny(Bidi);
            while (at >= 0)
            {
                bool inString = false;
                foreach (var l in st.Strings) if (!l.IsChar && at > l.Index && at < l.End) { inString = true; break; }
                if (!inString)
                {
                    int line = st.LineOf(at);
                    Report.Add(item, "obf.bidi", Severity.Medium, Category.Obfuscation, Loc.T("코드 모양을 바꾸는 보이지 않는 문자"),
                        Loc.T("방향 제어 문자가 코드나 주석에 들어 있습니다. 화면에 보이는 코드와 실제로 컴파일되는 코드가 다를 수 있습니다(Trojan Source)."), line, Short(st.LineText(line)));
                    return;
                }
                at = src.IndexOfAny(Bidi, at + 1);
            }
        }
    }

    static class Report
    {
        public static void Add(PackageItem item, Rule rule, int line, string snippet)
        {
            Add(item, rule.Id, rule.Severity, rule.Category, rule.Title, rule.Detail, line, snippet);
        }

        public static void Add(PackageItem item, string id, Severity sev, Category cat, string title, string detail, int line, string snippet)
        {
            foreach (var f in item.Findings)
            {
                if (f.RuleId != id) continue;
                if (line > 0 && line != f.Line && !f.MoreLines.Contains(line)) f.MoreLines.Add(line);
                return;
            }
            item.Findings.Add(new Finding
            {
                RuleId = id, Severity = sev, Category = cat, Title = title, Detail = detail, Line = line, Snippet = snippet,
            });
        }

        public static void AddUrls(PackageItem item, List<string> urls)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < urls.Count && i < 8; i++) { if (i > 0) sb.Append('\n'); sb.Append(urls[i]); }
            if (urls.Count > 8) sb.Append(Loc.T("\n외 ")).Append(urls.Count - 8).Append(Loc.T("개"));
            Add(item, "str.url", Severity.Info, Category.Network, Loc.T("외부 주소 ") + urls.Count + Loc.T("개"), sb.ToString(), 0, null);
        }
    }
}
