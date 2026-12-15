using System;
using System.Collections.Generic;
using System.Text;

namespace Haetae
{
    public struct StringLiteral
    {
        public int Index;     // 원문에서 시작 위치
        public string Value;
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
            int i = 0, n = s.Length;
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
                    i = Math.Min(j + 1, n);
                }
                else if (c == '"' || ((c == '@' || c == '$') && (next == '"' || ((next == '@' || next == '$') && i + 2 < n && s[i + 2] == '"'))))
                {
                    bool verbatim = false;
                    int start = i;
                    while (s[i] != '"') { if (s[i] == '@') verbatim = true; i++; }
                    i++; // 여는 따옴표
                    var val = new StringBuilder();
                    while (i < n)
                    {
                        char d = s[i];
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
                    i++; // 닫는 따옴표
                    strings.Add(new StringLiteral { Index = start, Value = val.ToString() });
                }
                else i++;
            }
            return sb.ToString();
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
                case '0': return "\0";
                case '\\': return "\\";
                case '"': return "\"";
                case '\'': return "'";
                case 'x':
                case 'u':
                    {
                        int max = e == 'u' ? 4 : 4, v = 0, k = 0;
                        while (k < max && i < s.Length && Uri.IsHexDigit(s[i])) { v = v * 16 + Convert.ToInt32(s[i].ToString(), 16); i++; k++; }
                        return ((char)v).ToString();
                    }
                default: return e.ToString();
            }
        }
    }
}
