using System;
using System.Collections.Generic;
using System.Globalization;

namespace Haetae
{
    public enum Lang { Korean, Japanese }

    /// <summary>
    /// Text in two languages. The Korean source string is the key, and the Japanese comes from Loc.Ja.cs (generated from tools/loc/ja.tsv).
    /// A missing translation falls back to Korean, and the tests (haetae loc-check) catch any gaps.
    /// </summary>
    public static partial class Loc
    {
        public static Lang Current = Detect();

        static Lang Detect()
        {
            var e = Environment.GetEnvironmentVariable("HAETAE_LANG");
            if (e == "ja") return Lang.Japanese;
            if (e == "ko") return Lang.Korean;
            return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja" ? Lang.Japanese : Lang.Korean;
        }

        public static string T(string ko)
        {
            if (Current == Lang.Japanese && ko != null)
            {
                string ja;
                if (Ja.TryGetValue(ko, out ja)) return ja;
            }
            return ko;
        }

        /// <summary>For text that arrives from the sandbox runner: an exact match, or a known prefix such as "메뉴를 눌렀을 때: ".</summary>
        public static string Prefixed(string s)
        {
            if (Current != Lang.Japanese || string.IsNullOrEmpty(s)) return s;
            string ja;
            if (Ja.TryGetValue(s, out ja)) return ja;
            foreach (var kv in Ja)
                if (kv.Key.EndsWith(": ") && s.StartsWith(kv.Key, StringComparison.Ordinal)) return kv.Value + s.Substring(kv.Key.Length);
            return s;
        }

        public static bool Has(string ko) { return Ja.ContainsKey(ko); }
    }
}
