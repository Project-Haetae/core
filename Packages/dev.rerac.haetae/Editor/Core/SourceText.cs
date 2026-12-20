using System;
using System.Collections.Generic;
using System.Text;

namespace Haetae
{
    public struct StringLiteral
    {
        public int Index;     // 원문에서 시작 위치
        public int End;       // 닫는 따옴표 다음 위치
        public string Value;
        public bool IsChar;   // '...' 글자 상수
    }

    /// <summary>
    /// C# 소스를 "코드만 남긴 버전"으로 바꾼다. 주석은 공백으로, 문자열 안쪽도 공백으로 지워서
    /// 주석 처리된 코드나 문자열 속 단어 때문에 생기는 오탐을 줄인다. 줄/열 위치는 그대로 유지한다.
    /// </summary>
    public sealed class SourceText
    {
        public readonly string Original;
        public readonly string Code;
        public readonly List<StringLiteral> Strings = new List<StringLiteral>();
        readonly List<int> lineStarts = new List<int>();

        public SourceText(string src)
        {
            Original = src;
            lineStarts.Add(0);
            for (int i = 0; i < src.Length; i++) if (src[i] == '\n') lineStarts.Add(i + 1);
            Code = Strip(src, Strings);
            Normalize();
        }

        public int LineOf(int index)
        {
            int lo = 0, hi = lineStarts.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (lineStarts[mid] <= index) lo = mid; else hi = mid - 1;
            }
            return lo + 1;
        }

        public string LineText(int line)
        {
            if (line < 1 || line > lineStarts.Count) return "";
            int start = lineStarts[line - 1];
            int end = line < lineStarts.Count ? lineStarts[line] : Original.Length;
            var s = Original.Substring(start, end - start).Trim();
            return s.Length > 180 ? s.Substring(0, 177) + "..." : s;
        }

        public int LineCount { get { return lineStarts.Count; } }

        public int LongestLine
        {
            get
            {
                int max = 0;
                for (int i = 0; i < lineStarts.Count; i++)
                {
                    int end = i + 1 < lineStarts.Count ? lineStarts[i + 1] : Original.Length;
                    max = Math.Max(max, end - lineStarts[i]);
                }
                return max;
            }
        }

        static string Strip(string s, List<StringLiteral> strings)
        {
            var sb = new StringBuilder(s);
            ScanCode(s, 0, sb, strings, false);
            strings.Sort((a, b) => a.Index.CompareTo(b.Index)); // 보간 구멍 안의 문자열이 바깥 문자열보다 먼저 들어가므로
            return sb.ToString();
        }

        // 코드를 읽는다. inHole이면 보간 문자열의 { } 안쪽이고, 짝이 맞는 '}'의 위치를 돌려준다.
        // { } 안쪽은 코드로 남긴다: $"{Process.Start(x)}"의 Process.Start도 규칙이 본다.
        static int ScanCode(string s, int i, StringBuilder sb, List<StringLiteral> strings, bool inHole)
        {
            int n = s.Length, depth = 0;
            while (i < n)
            {
                char c = s[i];
                char next = i + 1 < n ? s[i + 1] : '\0';
                if (c == '/' && next == '/')
                {
                    while (i < n && s[i] != '\n') { sb[i] = ' '; i++; }
                }
                else if (c == '/' && next == '*')
                {
                    while (i < n && !(s[i] == '*' && i + 1 < n && s[i + 1] == '/')) { if (s[i] != '\n') sb[i] = ' '; i++; }
                    if (i < n) { sb[i] = ' '; sb[i + 1] = ' '; i += 2; }
                }
                else if (c == '\'')
                {
                    int j = i + 1;
                    while (j < n && s[j] != '\'' && s[j] != '\n') { if (s[j] == '\\') j++; j++; }
                    for (int k = i + 1; k < j && k < n; k++) sb[k] = ' ';
                    // 글자 값도 기록한다: new[] { 'c', 'm', 'd' }처럼 글자로 조립한 단어를 잇기 위해.
                    if (j < n && s[j] == '\'' && j > i + 1)
                    {
                        int p = i + 1;
                        string v = s[p] == '\\' && p + 1 < j ? Unescape(s, ref p) : s.Substring(p, j - p);
                        strings.Add(new StringLiteral { Index = i, End = j + 1, Value = v, IsChar = true });
                    }
                    i = Math.Min(j + 1, n);
                }
                else if (c == '"' || ((c == '@' || c == '$') && (next == '"' || ((next == '@' || next == '$') && i + 2 < n && s[i + 2] == '"'))))
                {
                    i = ScanString(s, i, sb, strings);
                }
                else if (inHole)
                {
                    if (c == '(' || c == '[' || c == '{') depth++;
                    else if (c == ')' || c == ']') depth--;
                    else if (c == '}') { if (depth <= 0) return i; depth--; }
                    else if (c == ':' && depth <= 0 && next != ':' && (i == 0 || s[i - 1] != ':'))
                    {
                        // {x:N2}의 서식 부분. (조건 연산자는 구멍 안에서 괄호로 감싸야 하므로 여기 오지 않는다)
                        while (i < n && s[i] != '}' && s[i] != '"' && s[i] != '\n') { sb[i] = ' '; i++; }
                        continue;
                    }
                    i++;
                }
                else i++;
            }
            return i;
        }

        // 문자열 하나를 읽고 그다음 위치를 돌려준다. 안쪽은 공백으로 지우고(따옴표와 접두사는 남김) 값을 기록한다.
        static int ScanString(string s, int i, StringBuilder sb, List<StringLiteral> strings)
        {
            int n = s.Length, start = i;
            bool verbatim = false, interp = false;
            while (s[i] != '"') { if (s[i] == '@') verbatim = true; else interp = true; i++; }
            i++; // 여는 따옴표
            var val = new StringBuilder();
            while (i < n)
            {
                char d = s[i];
                if (interp && (d == '{' || d == '}'))
                {
                    if (i + 1 < n && s[i + 1] == d) { val.Append(d); sb[i] = ' '; sb[i + 1] = ' '; i += 2; continue; }
                    if (d == '{') { i = Math.Min(ScanCode(s, i + 1, sb, strings, true) + 1, n); continue; }
                }
                if (verbatim)
                {
                    if (d == '"') { if (i + 1 < n && s[i + 1] == '"') { val.Append('"'); sb[i] = ' '; sb[i + 1] = ' '; i += 2; continue; } break; }
                }
                else
                {
                    if (d == '\n') break;
                    if (d == '"') break;
                    if (d == '\\' && i + 1 < n)
                    {
                        int from = i;
                        val.Append(Unescape(s, ref i));
                        for (int k = from; k < i && k < n; k++) sb[k] = ' ';
                        continue;
                    }
                }
                val.Append(d);
                if (d != '\n') sb[i] = ' ';
                i++;
            }
            strings.Add(new StringLiteral { Index = start, End = Math.Min(i + 1, n), Value = val.ToString() });
            return i + 1; // 닫는 따옴표 다음
        }

        // s[i] == '\\'. i를 이스케이프 다음으로 옮기고 해석한 문자를 돌려준다. (원문 표시용 sb는 건드리지 않음)
        static string Unescape(string s, ref int i)
        {
            char e = s[i + 1];
            i += 2;
            switch (e)
            {
                case 'n': return "\n";
                case 'r': return "\r";
                case 't': return "\t";
                case 'a': return "\a";
                case 'b': return "\b";
                case 'f': return "\f";
                case 'v': return "\v";
                case '0': return "\0";
                case '\\': return "\\";
                case '"': return "\"";
                case '\'': return "'";
                case 'x': return Hex(s, ref i, 1, 4);  // \x는 1~4자리
                case 'u': return Hex(s, ref i, 4, 4);
                case 'U': return Hex(s, ref i, 8, 8);
                default: return e.ToString();
            }
        }

        static string Hex(string s, ref int i, int min, int max)
        {
            int v = 0, k = 0;
            while (k < max && i + k < s.Length && Uri.IsHexDigit(s[i + k])) { v = v * 16 + Convert.ToInt32(s[i + k].ToString(), 16); k++; }
            if (k < min) return "";
            i += k;
            return CodePoint(v);
        }

        static string CodePoint(int v)
        {
            if (v < 0 || v > 0x10FFFF) return "";
            return v < 0x10000 ? ((char)v).ToString() : char.ConvertFromUtf32(v);
        }

        /// <summary>
        /// 식별자에 쓴 \uXXXX·\UXXXXXXXX를 실제 글자로 바꾼 코드. Pro\u0063ess.Start도 Process.Start로 보인다.
        /// 길이가 달라지므로 원문 위치는 Map으로 찾는다. 이스케이프가 없으면 null.
        /// </summary>
        public string Normalized { get; private set; }
        List<int> map;
        public int MapIndex(int normalizedIndex) { return map[Math.Min(normalizedIndex, map.Count - 1)]; }

        void Normalize()
        {
            if (Code.IndexOf('\\') < 0) return; // 문자열·주석을 지운 코드에 역슬래시가 있으면 식별자 이스케이프뿐이다
            var nb = new StringBuilder(Code.Length);
            map = new List<int>(Code.Length);
            for (int i = 0; i < Code.Length;)
            {
                if (Code[i] == '\\' && i + 1 < Code.Length && (Code[i + 1] == 'u' || Code[i + 1] == 'U'))
                {
                    int j = i + 2;
                    var ch = Hex(Code, ref j, Code[i + 1] == 'u' ? 4 : 8, Code[i + 1] == 'u' ? 4 : 8);
                    if (ch.Length > 0) { foreach (var c in ch) { nb.Append(c); map.Add(i); } i = j; continue; }
                }
                nb.Append(Code[i]); map.Add(i); i++;
            }
            if (map.Count == 0) { map = null; return; }
            Normalized = nb.ToString();
        }
    }
}
