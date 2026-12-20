using System;
using System.Collections.Generic;
using System.Text;

namespace Haetae
{
    /// <summary>
    /// PE 파일과 .NET 메타데이터를 직접 읽는다. 코드를 실행하거나 로드하지 않는다.
    /// DLL이 어떤 외부 API(타입·메서드)를 참조하는지, 어떤 네이티브 함수를 부르는지를 뽑는다.
    /// </summary>
    public sealed class PeInfo
    {
        public bool IsPe;
        public bool IsManaged;
        public bool ILOnly = true;
        public bool Is64;
        public readonly List<string> TypeRefs = new List<string>();
        public readonly List<string> MemberRefs = new List<string>();   // Namespace.Type::Member
        public readonly List<string> NativeImports = new List<string>(); // module!function (P/Invoke)
        public readonly List<string> PeImports = new List<string>();     // module!function (PE import·delay-load 표)
        public readonly List<string> AssemblyRefs = new List<string>();
        public readonly List<string> UserStrings = new List<string>();
        public readonly List<string> DefinedNames = new List<string>();  // 자기 타입·메서드 이름
        public int ResourceCount;
        public string AssemblyName;
        internal readonly List<KeyValuePair<string, int>> ResourceRows = new List<KeyValuePair<string, int>>(); // 이 파일 안에 든 리소스: 이름, 오프셋
        public readonly List<KeyValuePair<string, byte[]>> EmbeddedPes = new List<KeyValuePair<string, byte[]>>(); // 리소스 안에서 찾은 EXE·DLL
        public string Error;
    }

    public static class DllAnalyzer
    {
        public static void Analyze(PackageItem item, PeInfo pe)
        {
            if (!pe.IsManaged)
            {
                item.Kind = ItemKind.NativeBinary;
                Report.Add(item, "dll.native", Severity.High, Category.Native, Loc.T("네이티브 DLL (내용 검사 불가)"),
                    Loc.T("C/C++ 등으로 만든 기계어 파일입니다. 이 도구로는 안을 들여다볼 수 없고, 로드되면 PC에서 무엇이든 할 수 있습니다. 믿을 수 있는 배포처인지 확인하세요."), 0, null);
                CheckPeImports(item, pe);
                return;
            }
            if (pe.Error != null)
                Report.Add(item, "dll.parse", Severity.Medium, Category.Obfuscation, Loc.T("DLL 구조를 끝까지 읽지 못함"),
                    Loc.T("메타데이터가 일반적이지 않습니다(") + pe.Error + Loc.T("). 일부러 분석을 방해하도록 만든 파일일 수 있습니다."), 0, null);
            if (!pe.ILOnly)
                Report.Add(item, "dll.mixed", Severity.High, Category.Native, Loc.T("네이티브 코드가 섞인 DLL"),
                    Loc.T("C++/CLI처럼 기계어가 함께 들어 있어 내용 전체를 검사할 수 없습니다."), 0, null);
            if (!pe.ILOnly) CheckPeImports(item, pe);

            if (Scanner.ProtectedAssembly(pe.AssemblyName))
                Report.Add(item, "dll.name", Severity.High, Category.Overwrite, Loc.T("공식 어셈블리 이름을 쓰는 DLL"),
                    Loc.T("어셈블리 이름이 '") + pe.AssemblyName + Loc.T("'입니다. VRChat SDK·Unity·.NET·Haetae가 쓰는 이름이라, 그 어셈블리를 부르는 코드가 이 DLL을 대신 불러올 수 있습니다."), 0, null);

            var apis = new List<string>(pe.TypeRefs);
            apis.AddRange(pe.MemberRefs);
            foreach (var rule in Rules.Api)
            {
                var hits = new List<string>();
                foreach (var a in apis) if (rule.Pattern.IsMatch(a) && !hits.Contains(a)) hits.Add(a);
                if (hits.Count == 0) continue;
                var detail = (rule.Detail == null ? "" : rule.Detail + "\n") + Loc.T("참조: ") + string.Join(", ", hits.GetRange(0, Math.Min(4, hits.Count)).ToArray())
                             + (hits.Count > 4 ? Loc.T(" 외 ") + (hits.Count - 4) + Loc.T("개") : "");
                Report.Add(item, rule.Id, rule.Severity, rule.Category, rule.Title, detail, 0, null);
            }

            if (pe.NativeImports.Count > 0)
            {
                var danger = new List<string>();
                foreach (var imp in pe.NativeImports)
                {
                    int bang = imp.IndexOf('!');
                    var fn = bang < 0 ? imp : imp.Substring(bang + 1);
                    if (Rules.DangerousImports.Contains(fn)) danger.Add(imp);
                }
                var list = danger.Count > 0 ? danger : pe.NativeImports;
                var shown = string.Join(", ", list.GetRange(0, Math.Min(6, list.Count)).ToArray()) + (list.Count > 6 ? Loc.T(" 외 ") + (list.Count - 6) + Loc.T("개") : "");
                Report.Add(item, "dll.pinvoke", Severity.High, Category.Native,
                    danger.Count > 0 ? Loc.T("위험한 Windows API 호출") : Loc.T("Windows API 직접 호출 (P/Invoke)"),
                    (danger.Count > 0 ? Loc.T("프로그램 실행·메모리 조작·다운로드 등에 쓰이는 함수를 부릅니다.\n") : Loc.T("네이티브 함수 ") + pe.NativeImports.Count + Loc.T("개를 부릅니다.\n")) + shown, 0, null);
            }

            var urls = new List<string>();
            foreach (var s in pe.UserStrings)
                foreach (var rule in Rules.Strings)
                {
                    var m = rule.Pattern.Match(s);
                    if (!m.Success) continue;
                    if (rule.Id == "str.url") { if (!urls.Contains(m.Value)) urls.Add(m.Value); continue; }
                    Report.Add(item, rule.Id, rule.Severity, rule.Category, rule.Title, rule.Detail, 0, Trim(s));
                }
            if (urls.Count > 0) Report.AddUrls(item, urls);

            // 난독화
            var marks = new List<string>();
            var all = new List<string>(pe.TypeRefs); all.AddRange(pe.DefinedNames);
            foreach (var n in all)
                foreach (var mark in Rules.ObfuscatorMarks)
                    if (n.IndexOf(mark, StringComparison.OrdinalIgnoreCase) >= 0 && !marks.Contains(mark)) marks.Add(mark);
            int weird = 0;
            foreach (var n in pe.DefinedNames) if (LooksObfuscated(n)) weird++;
            if (marks.Count > 0)
                Report.Add(item, "dll.obfuscator", Severity.Medium, Category.Obfuscation, Loc.T("난독화 도구 흔적"),
                    Loc.T("코드를 읽기 어렵게 만드는 도구(") + string.Join(", ", marks.ToArray()) + Loc.T(")의 흔적이 있습니다."), 0, null);
            else if (pe.DefinedNames.Count >= 12 && weird * 100 / pe.DefinedNames.Count >= 30)
                Report.Add(item, "dll.weirdnames", Severity.Medium, Category.Obfuscation, Loc.T("알아보기 힘든 이름이 많음"),
                    Loc.T("클래스·메서드 이름 ") + pe.DefinedNames.Count + Loc.T("개 중 ") + weird + Loc.T("개가 깨진 글자이거나 의미 없는 이름입니다. 난독화된 DLL일 수 있습니다."), 0, null);

            if (pe.ResourceCount > 0)
                Report.Add(item, "dll.resources", Severity.Info, Category.Obfuscation, Loc.T("내장 리소스 ") + pe.ResourceCount + Loc.T("개"),
                    Loc.T("DLL 안에 파일이 들어 있습니다. 이미지·번역 파일인 경우가 많지만 다른 DLL을 숨길 수도 있습니다."), 0, null);

            // 리소스 안에 든 EXE·DLL: 묶음 도구(Costura 등)도 쓰지만 검사를 피해 코드를 숨기는 데도 쓴다. 안쪽도 똑같이 검사해서 올린다.
            if (pe.EmbeddedPes.Count > 0)
            {
                var names = new List<string>();
                foreach (var em in pe.EmbeddedPes) names.Add("· " + em.Key + " (" + em.Value.Length + Loc.T(" 바이트)"));
                Report.Add(item, "dll.embedded", Severity.Medium, Category.Obfuscation, Loc.T("DLL 안에 숨긴 다른 DLL"),
                    Loc.T("내장 리소스 안에 실행 파일이 들어 있습니다. 실행 중에 꺼내 불러올 수 있어서, 안쪽도 같이 검사했습니다.\n") + string.Join("\n", names.ToArray()), 0, null);
            }
            foreach (var em in pe.EmbeddedPes)
            {
                var inner = new PackageItem { Path = item.Path + "!" + em.Key, Guid = item.Guid };
                Analyze(inner, Parse(em.Value, false));
                foreach (var f in inner.Findings)
                    if (f.RuleId != "dll.refs" && f.RuleId != "dll.resources")
                        Report.Add(item, f.RuleId, f.Severity, f.Category, f.Title,
                            Loc.T("(내장 리소스 '") + em.Key + Loc.T("' 안의 파일) ") + f.Detail, 0, f.Snippet);
            }

            if (pe.AssemblyRefs.Count > 0)
                Report.Add(item, "dll.refs", Severity.Info, Category.Other, Loc.T("참조하는 라이브러리"),
                    (pe.AssemblyName != null ? pe.AssemblyName + " → " : "") + string.Join(", ", pe.AssemblyRefs.ToArray()), 0, null);
        }

        /// <summary>
        /// 네이티브 코드가 가져오는 Windows 함수(import 표). 코드는 못 보지만 무엇을 부를 수 있는지는 보인다.
        /// 가져오는 함수가 거의 없고 LoadLibrary·GetProcAddress뿐이면, 실제로 부를 함수를 숨겨 둔 것(패커)일 수 있다.
        /// </summary>
        static void CheckPeImports(PackageItem item, PeInfo pe)
        {
            if (pe.PeImports.Count == 0) return;
            foreach (var rule in Rules.NativeImports)
            {
                var hits = new List<string>();
                foreach (var imp in pe.PeImports) if (rule.Pattern.IsMatch(imp) && !hits.Contains(imp)) hits.Add(imp);
                if (hits.Count == 0) continue;
                var detail = (rule.Detail == null ? "" : rule.Detail + "\n") + Loc.T("가져오는 함수: ") + string.Join(", ", hits.GetRange(0, Math.Min(4, hits.Count)).ToArray())
                             + (hits.Count > 4 ? Loc.T(" 외 ") + (hits.Count - 4) + Loc.T("개") : "");
                Report.Add(item, rule.Id, rule.Severity, rule.Category, rule.Title, detail, 0, null);
            }
            bool load = false, proc = false;
            foreach (var imp in pe.PeImports)
            {
                var fn = imp.Substring(imp.IndexOf('!') + 1);
                if (fn.StartsWith("LoadLibrary", StringComparison.OrdinalIgnoreCase) || fn == "LdrLoadDll") load = true;
                if (fn == "GetProcAddress" || fn == "LdrGetProcedureAddress") proc = true;
            }
            if (load && proc && pe.PeImports.Count <= 8)
                Report.Add(item, "native.packed", Severity.Medium, Category.Obfuscation, Loc.T("가져오는 함수를 숨김"),
                    Loc.T("Windows 함수를 ") + pe.PeImports.Count + Loc.T("개만 가져오고, 나머지는 실행 중에 찾아 부릅니다. 압축하거나 숨긴 DLL에서 흔한 모양입니다.\n") + string.Join(", ", pe.PeImports.ToArray()), 0, null);
        }

        static string Trim(string s) { s = s.Replace("\n", " ").Replace("\r", " "); return s.Length > 140 ? s.Substring(0, 137) + "..." : s; }

        static bool LooksObfuscated(string n)
        {
            if (n.Length == 0) return true;
            if (n == ".ctor" || n == ".cctor" || n == "<Module>") return false;
            foreach (var c in n)
            {
                if (c < 0x20 || (c >= 0x7F && !char.IsLetter(c))) return true;
                if (char.IsLetter(c) && c > 0x24F && !(c >= 0xAC00 && c <= 0xD7A3) && !(c >= 0x3040 && c <= 0x9FFF)) return true; // 한·중·일 외 특이 문자
            }
            return false;
        }

        // ───────────────────────── PE / 메타데이터 읽기 ─────────────────────────

        public static PeInfo Parse(byte[] b) { return Parse(b, true); }

        /// <param name="embedded">리소스 안의 EXE·DLL도 찾을지. 그렇게 찾은 파일 안에서는 다시 찾지 않는다(압축 폭탄 방지).</param>
        public static PeInfo Parse(byte[] b, bool embedded)
        {
            var pe = new PeInfo();
            try { ParseInto(b, pe, embedded); }
            catch (Exception e) { if (pe.IsManaged) pe.Error = e.Message; }
            return pe;
        }

        static void ParseInto(byte[] b, PeInfo pe, bool embedded)
        {
            if (b.Length < 0x40 || b[0] != 'M' || b[1] != 'Z') return;
            int lfanew = I32(b, 0x3C);
            if (lfanew <= 0 || lfanew + 24 > b.Length || I32(b, lfanew) != 0x00004550) return;
            pe.IsPe = true;
            int numSections = U16(b, lfanew + 6);
            int optSize = U16(b, lfanew + 20);
            int opt = lfanew + 24;
            int magic = U16(b, opt);
            pe.Is64 = magic == 0x20B;
            int dirBase = opt + (pe.Is64 ? 112 : 96);
            int numDirs = I32(b, dirBase - 4);

            int secTable = opt + optSize;
            var secs = new List<int[]>();
            for (int i = 0; i < numSections && i < 96; i++)
            {
                int s = secTable + i * 40;
                secs.Add(new[] { I32(b, s + 12), Math.Max(I32(b, s + 8), I32(b, s + 16)), I32(b, s + 20) }); // va, size, rawptr
            }
            Func<int, int> off = rva =>
            {
                foreach (var s in secs) if (rva >= s[0] && rva < s[0] + s[1]) return rva - s[0] + s[2];
                throw new FormatException(Loc.T("RVA 범위 밖"));
            };

            // 가져오는 Windows 함수(import·delay-load 표): 네이티브 DLL도 실행하지 않고 무엇을 부르는지 알 수 있다
            try { if (numDirs > 1) ReadImports(b, I32(b, dirBase + 8), off, pe.Is64, false, pe.PeImports); } catch (Exception) { }
            try { if (numDirs > 13) ReadImports(b, I32(b, dirBase + 13 * 8), off, pe.Is64, true, pe.PeImports); } catch (Exception) { }

            if (numDirs <= 14) return;
            int cliRva = I32(b, dirBase + 14 * 8);
            if (cliRva == 0) return;
            pe.IsManaged = true;

            int cli = off(cliRva);
            int metaRva = I32(b, cli + 8);
            uint flags = (uint)I32(b, cli + 16);
            pe.ILOnly = (flags & 1) != 0;
            int meta = off(metaRva);
            if (I32(b, meta) != 0x424A5342) throw new FormatException(Loc.T("BSJB 서명 없음"));
            int verLen = I32(b, meta + 12);
            int p = meta + 16 + verLen;
            int streams = U16(b, p + 2);
            p += 4;
            int tablesOff = -1, stringsOff = -1, usOff = -1, usSize = 0, blobOff = -1;
            for (int i = 0; i < streams; i++)
            {
                int so = I32(b, p), ss = I32(b, p + 4);
                p += 8;
                int nameStart = p;
                while (b[p] != 0) p++;
                var name = Encoding.ASCII.GetString(b, nameStart, p - nameStart);
                p = nameStart + ((p - nameStart + 4) & ~3);
                if (name == "#~" || name == "#-") tablesOff = meta + so;
                else if (name == "#Strings") stringsOff = meta + so;
                else if (name == "#Blob") blobOff = meta + so;
                else if (name == "#US") { usOff = meta + so; usSize = ss; }
            }
            if (usOff >= 0) ReadUserStrings(b, usOff, usSize, pe.UserStrings);
            if (tablesOff < 0 || stringsOff < 0) throw new FormatException(Loc.T("메타데이터 테이블 없음"));
            new Tables(b, tablesOff, stringsOff, blobOff).Fill(pe);

            int resRva = I32(b, cli + 24), resSize = I32(b, cli + 28);
            long budget = MaxInflate;
            if (embedded && resRva != 0 && resSize > 0 && pe.ResourceRows.Count > 0)
            {
                int res = off(resRva);
                foreach (var row in pe.ResourceRows)
                {
                    if (pe.EmbeddedPes.Count >= 8) break;
                    long at = (long)res + (uint)row.Value;
                    if (at < 0 || at + 4 > b.Length) continue;
                    int len = I32(b, (int)at);
                    if (len <= 0 || at + 4 + len > b.Length) continue;
                    FindPes(b, (int)at + 4, len, row.Key, pe.EmbeddedPes, ref budget);
                }
            }
        }

        /// <summary>
        /// PE의 import 표(또는 delay-load 표)에서 "모듈!함수"를 읽는다. 서수로만 가져오는 함수는 "모듈!#번호".
        /// 표가 비정상이어도 멈추도록 모듈·함수 수에 상한을 둔다.
        /// </summary>
        static void ReadImports(byte[] b, int dirRva, Func<int, int> off, bool is64, bool delay, List<string> outList)
        {
            if (dirRva == 0) return;
            int d = off(dirRva), size = delay ? 32 : 20;
            for (int n = 0; n < 512 && d + size <= b.Length && outList.Count < 4096; n++, d += size)
            {
                int nameRva, thunkRva;
                if (delay)
                {
                    int attrs = I32(b, d);
                    nameRva = I32(b, d + 4);
                    thunkRva = I32(b, d + 16);   // import name table
                    if (nameRva == 0) break;
                    if ((attrs & 1) == 0) continue;   // 아주 옛날 형식(VA): 건너뜀
                }
                else
                {
                    int oft = I32(b, d), ft = I32(b, d + 16);
                    nameRva = I32(b, d + 12);
                    if (nameRva == 0 && oft == 0 && ft == 0) break;
                    thunkRva = oft != 0 ? oft : ft;
                }
                string mod = CStr(b, off(nameRva), 256);
                int t = off(thunkRva);
                for (int k = 0; k < 4096 && outList.Count < 4096; k++, t += is64 ? 8 : 4)
                {
                    if (t + (is64 ? 8 : 4) > b.Length) break;
                    long v = is64 ? BitConverter.ToInt64(b, t) : (uint)I32(b, t);
                    if (v == 0) break;
                    bool ordinal = is64 ? v < 0 : (v & 0x80000000L) != 0;
                    outList.Add(mod + "!" + (ordinal ? "#" + (v & 0xFFFF) : CStr(b, off((int)(v & 0x7FFFFFFF)) + 2, 256)));
                }
            }
        }

        static string CStr(byte[] b, int at, int max)
        {
            int e = at;
            while (e < b.Length && e - at < max && b[e] != 0) e++;
            return Encoding.ASCII.GetString(b, at, e - at);
        }

        const int MaxInflate = 96 << 20;   // DLL 하나에서 풀어 볼 총량
        static readonly byte[] DosStub = Encoding.ASCII.GetBytes("This program cannot be run in DOS mode");

        /// <summary>
        /// 리소스 데이터 안의 EXE·DLL: 맨 앞이 MZ, gzip·deflate로 압축한 MZ(Costura 같은 묶음 도구가 흔히 씀),
        /// 또는 .resources 등 중간에 박힌 MZ(DOS 안내 문구로 찾는다). 압축은 풀 크기에 상한을 둔다.
        /// </summary>
        static void FindPes(byte[] b, int start, int len, string name, List<KeyValuePair<string, byte[]>> found, ref long budget)
        {
            var data = new byte[len];
            Buffer.BlockCopy(b, start, data, 0, len);
            if (len >= 2 && data[0] == 'M' && data[1] == 'Z') { found.Add(new KeyValuePair<string, byte[]>(name, data)); return; }
            var inflated = Inflate(data, len >= 2 && data[0] == 0x1f && data[1] == 0x8b, ref budget);
            if (inflated != null && inflated.Length >= 2 && inflated[0] == 'M' && inflated[1] == 'Z') { found.Add(new KeyValuePair<string, byte[]>(name, inflated)); return; }
            for (int i = IndexOf(data, DosStub, 0); i >= 0 && found.Count < 8; i = IndexOf(data, DosStub, i + 1))
            {
                int mz = i - 0x4E;
                if (mz < 0 || data[mz] != 'M' || data[mz + 1] != 'Z') continue;
                var pe = new byte[len - mz];
                Buffer.BlockCopy(data, mz, pe, 0, pe.Length);
                found.Add(new KeyValuePair<string, byte[]>(name, pe));
            }
        }

        static byte[] Inflate(byte[] data, bool gzip, ref long budget)
        {
            try
            {
                using (var src = new System.IO.MemoryStream(data))
                using (var z = gzip ? (System.IO.Stream)new System.IO.Compression.GZipStream(src, System.IO.Compression.CompressionMode.Decompress)
                                    : new System.IO.Compression.DeflateStream(src, System.IO.Compression.CompressionMode.Decompress))
                {
                    var head = new byte[2];
                    int n = z.Read(head, 0, 2);
                    if (n < 2 || head[0] != 'M' || head[1] != 'Z') return null;
                    var outp = new System.IO.MemoryStream();
                    outp.Write(head, 0, 2);
                    var buf = new byte[81920];
                    int r;
                    while ((r = z.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (outp.Length + r > budget) break;
                        outp.Write(buf, 0, r);
                    }
                    budget -= outp.Length;
                    return outp.ToArray();
                }
            }
            catch { return null; }
        }

        static int IndexOf(byte[] hay, byte[] needle, int from)
        {
            for (int i = from; i <= hay.Length - needle.Length; i++)
            {
                if (hay[i] != needle[0]) continue;
                int k = 1;
                while (k < needle.Length && hay[i + k] == needle[k]) k++;
                if (k == needle.Length) return i;
            }
            return -1;
        }

        static void ReadUserStrings(byte[] b, int start, int size, List<string> outList)
        {
            int p = start + 1, end = Math.Min(b.Length, start + size);
            while (p < end)
            {
                int len, hdr = b[p];
                if ((hdr & 0x80) == 0) { len = hdr; p += 1; }
                else if ((hdr & 0xC0) == 0x80) { len = ((hdr & 0x3F) << 8) | b[p + 1]; p += 2; }
                else { len = ((hdr & 0x1F) << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3]; p += 4; }
                if (len <= 0) continue;
                if (p + len > end) break;
                if (len > 1) outList.Add(Encoding.Unicode.GetString(b, p, len - 1));
                p += len;
            }
        }

        internal static int I32(byte[] b, int o) { return b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24); }
        internal static int U16(byte[] b, int o) { return b[o] | (b[o + 1] << 8); }

        sealed class Tables
        {
            // 열 종류: 음수는 고정 크기, 0..63은 테이블 인덱스, 100+는 코드 인덱스, 200~202는 힙
            const int Str = 200, Guid = 201, Blob = 202;
            const int C2 = -2, C4 = -4;
            const int TypeDefOrRef = 100, HasConstant = 101, HasCustomAttribute = 102, HasFieldMarshal = 103, HasDeclSecurity = 104,
                MemberRefParent = 105, HasSemantics = 106, MethodDefOrRef = 107, MemberForwarded = 108, Implementation = 109,
                CustomAttributeType = 110, ResolutionScope = 111, TypeOrMethodDef = 112;

            static readonly int[][] Schema =
            {
                /*00 Module*/ new[] { C2, Str, Guid, Guid, Guid },
                /*01 TypeRef*/ new[] { ResolutionScope, Str, Str },
                /*02 TypeDef*/ new[] { C4, Str, Str, TypeDefOrRef, 0x04, 0x06 },
                /*03 FieldPtr*/ new[] { 0x04 },
                /*04 Field*/ new[] { C2, Str, Blob },
                /*05 MethodPtr*/ new[] { 0x06 },
                /*06 MethodDef*/ new[] { C4, C2, C2, Str, Blob, 0x08 },
                /*07 ParamPtr*/ new[] { 0x08 },
                /*08 Param*/ new[] { C2, C2, Str },
                /*09 InterfaceImpl*/ new[] { 0x02, TypeDefOrRef },
                /*0A MemberRef*/ new[] { MemberRefParent, Str, Blob },
                /*0B Constant*/ new[] { C2, HasConstant, Blob },
                /*0C CustomAttribute*/ new[] { HasCustomAttribute, CustomAttributeType, Blob },
                /*0D FieldMarshal*/ new[] { HasFieldMarshal, Blob },
                /*0E DeclSecurity*/ new[] { C2, HasDeclSecurity, Blob },
                /*0F ClassLayout*/ new[] { C2, C4, 0x02 },
                /*10 FieldLayout*/ new[] { C4, 0x04 },
                /*11 StandAloneSig*/ new[] { Blob },
                /*12 EventMap*/ new[] { 0x02, 0x14 },
                /*13 EventPtr*/ new[] { 0x14 },
                /*14 Event*/ new[] { C2, Str, TypeDefOrRef },
                /*15 PropertyMap*/ new[] { 0x02, 0x17 },
                /*16 PropertyPtr*/ new[] { 0x17 },
                /*17 Property*/ new[] { C2, Str, Blob },
                /*18 MethodSemantics*/ new[] { C2, 0x06, HasSemantics },
                /*19 MethodImpl*/ new[] { 0x02, MethodDefOrRef, MethodDefOrRef },
                /*1A ModuleRef*/ new[] { Str },
                /*1B TypeSpec*/ new[] { Blob },
                /*1C ImplMap*/ new[] { C2, MemberForwarded, Str, 0x1A },
                /*1D FieldRVA*/ new[] { C4, 0x04 },
                /*1E EncLog*/ new[] { C4, C4 },
                /*1F EncMap*/ new[] { C4 },
                /*20 Assembly*/ new[] { C4, C2, C2, C2, C2, C4, Blob, Str, Str },
                /*21 AssemblyProcessor*/ new[] { C4 },
                /*22 AssemblyOS*/ new[] { C4, C4, C4 },
                /*23 AssemblyRef*/ new[] { C2, C2, C2, C2, C4, Blob, Str, Str, Blob },
                /*24 AssemblyRefProcessor*/ new[] { C4, 0x23 },
                /*25 AssemblyRefOS*/ new[] { C4, C4, C4, 0x23 },
                /*26 File*/ new[] { C4, Str, Blob },
                /*27 ExportedType*/ new[] { C4, C4, Str, Str, Implementation },
                /*28 ManifestResource*/ new[] { C4, C4, Str, Implementation },
                /*29 NestedClass*/ new[] { 0x02, 0x02 },
                /*2A GenericParam*/ new[] { C2, C2, TypeOrMethodDef, Str },
                /*2B MethodSpec*/ new[] { MethodDefOrRef, Blob },
                /*2C GenericParamConstraint*/ new[] { 0x2A, TypeDefOrRef },
            };

            static readonly Dictionary<int, int[]> Coded = new Dictionary<int, int[]>
            {
                { TypeDefOrRef, new[] { 0x02, 0x01, 0x1B } },
                { HasConstant, new[] { 0x04, 0x08, 0x17 } },
                { HasCustomAttribute, new[] { 0x06, 0x04, 0x01, 0x02, 0x08, 0x09, 0x0A, 0x00, 0x0E, 0x17, 0x14, 0x11, 0x1A, 0x1B, 0x20, 0x23, 0x26, 0x27, 0x28, 0x2A, 0x2C, 0x2B } },
                { HasFieldMarshal, new[] { 0x04, 0x08 } },
                { HasDeclSecurity, new[] { 0x02, 0x06, 0x20 } },
                { MemberRefParent, new[] { 0x02, 0x01, 0x1A, 0x06, 0x1B } },
                { HasSemantics, new[] { 0x14, 0x17 } },
                { MethodDefOrRef, new[] { 0x06, 0x0A } },
                { MemberForwarded, new[] { 0x04, 0x06 } },
                { Implementation, new[] { 0x26, 0x23, 0x27 } },
                { CustomAttributeType, new[] { -1, -1, 0x06, 0x0A, -1 } },
                { ResolutionScope, new[] { 0x00, 0x1A, 0x23, 0x01 } },
                { TypeOrMethodDef, new[] { 0x02, 0x06 } },
            };

            readonly byte[] b;
            readonly int strings, blobs;
            readonly int[] rows = new int[64];
            readonly int[] tableStart = new int[64];
            readonly int[] rowSize = new int[64];
            readonly int[][] colOffsets = new int[64][];
            readonly int[][] colSizes = new int[64][];
            readonly int strIdx, guidIdx, blobIdx;

            public Tables(byte[] b, int start, int strings, int blobs)
            {
                this.b = b;
                this.strings = strings;
                this.blobs = blobs;
                int heapSizes = b[start + 6];
                strIdx = (heapSizes & 1) != 0 ? 4 : 2;
                guidIdx = (heapSizes & 2) != 0 ? 4 : 2;
                blobIdx = (heapSizes & 4) != 0 ? 4 : 2;
                long valid = BitConverter.ToInt64(b, start + 8);
                int p = start + 24;
                for (int t = 0; t < 64; t++)
                    if ((valid >> t & 1) != 0) { rows[t] = I32(b, p); p += 4; }
                if ((heapSizes & 0x40) != 0) p += 4;
                for (int t = 0; t < 64; t++)
                {
                    if (rows[t] == 0) continue;
                    if (t >= Schema.Length) throw new FormatException(Loc.T("알 수 없는 메타데이터 테이블 0x") + t.ToString("X2"));
                    var cols = Schema[t];
                    colOffsets[t] = new int[cols.Length];
                    colSizes[t] = new int[cols.Length];
                    int size = 0;
                    for (int c = 0; c < cols.Length; c++)
                    {
                        colOffsets[t][c] = size;
                        colSizes[t][c] = ColSize(cols[c]);
                        size += colSizes[t][c];
                    }
                    rowSize[t] = size;
                    tableStart[t] = p;
                    p += size * rows[t];
                    if (p > b.Length) throw new FormatException(Loc.T("메타데이터 테이블이 파일 밖으로 나감"));
                }
            }

            int ColSize(int kind)
            {
                if (kind == C2) return 2;
                if (kind == C4) return 4;
                if (kind == Str) return strIdx;
                if (kind == Guid) return guidIdx;
                if (kind == Blob) return blobIdx;
                if (kind < 64) return rows[kind] < 0x10000 ? 2 : 4;
                var tabs = Coded[kind];
                int bits = 0;
                while ((1 << bits) < tabs.Length) bits++;
                int max = 0;
                foreach (var t in tabs) if (t >= 0) max = Math.Max(max, rows[t]);
                return max < (1 << (16 - bits)) ? 2 : 4;
            }

            int Cell(int table, int row, int col)   // row: 1부터
            {
                int o = tableStart[table] + (row - 1) * rowSize[table] + colOffsets[table][col];
                return colSizes[table][col] == 2 ? U16(b, o) : I32(b, o);
            }

            string S(int index)
            {
                int p = strings + index, e = p;
                while (e < b.Length && b[e] != 0) e++;
                return Encoding.UTF8.GetString(b, p, e - p);
            }

            string TypeRefName(int row, int depth = 0)
            {
                string name = S(Cell(0x01, row, 1)), ns = S(Cell(0x01, row, 2));
                int scope = Cell(0x01, row, 0);
                if ((scope & 3) == 3 && (scope >> 2) > 0 && (scope >> 2) <= rows[0x01] && depth < 8) // 중첩 타입
                    return TypeRefName(scope >> 2, depth + 1) + "+" + name;
                return ns.Length > 0 ? ns + "." + name : name;
            }

            int Compressed(ref int p)
            {
                int x = b[p];
                if ((x & 0x80) == 0) { p += 1; return x; }
                if ((x & 0xC0) == 0x80) { p += 2; return ((x & 0x3F) << 8) | b[p - 1]; }
                p += 4; return ((x & 0x1F) << 24) | (b[p - 3] << 16) | (b[p - 2] << 8) | b[p - 1];
            }

            /// <summary>메서드 시그니처에서 첫 인자 형식을 "(string)", "(byte[])" 꼴로 돌려준다. 모르면 "(?)".</summary>
            string FirstParam(int blobIndex)
            {
                if (blobs < 0) return "(?)";
                try
                {
                    int p = blobs + blobIndex;
                    Compressed(ref p);                 // 길이
                    int conv = b[p++];
                    if ((conv & 0x10) != 0) Compressed(ref p); // 제네릭 인자 수
                    int count = Compressed(ref p);
                    int ret = b[p++];
                    if (ret == 0x12 || ret == 0x11) Compressed(ref p);
                    else if (ret > 0x0E) return "(?)";
                    if (count == 0) return "()";
                    int t = b[p];
                    if (t == 0x0E) return "(string)";
                    if (t == 0x1D && b[p + 1] == 0x05) return "(byte[])";
                    if (t == 0x12 || t == 0x11)
                    {
                        p++;
                        int tok = Compressed(ref p), tag = tok & 3, row = tok >> 2;
                        return tag == 1 && row >= 1 && row <= rows[0x01] ? "(" + TypeRefName(row) + ")" : "(object)";
                    }
                    return "(?)";
                }
                catch (IndexOutOfRangeException) { return "(?)"; }
            }

            public void Fill(PeInfo pe)
            {
                for (int r = 1; r <= rows[0x01]; r++) pe.TypeRefs.Add(TypeRefName(r));
                for (int r = 1; r <= rows[0x0A]; r++)
                {
                    int parent = Cell(0x0A, r, 0);
                    int tag = parent & 7, idx = parent >> 3;
                    if (tag == 1 && idx >= 1 && idx <= rows[0x01])
                    {
                        string type = TypeRefName(idx), member = S(Cell(0x0A, r, 1));
                        // Assembly.Load는 인자 종류(이름인지 바이트 배열인지)에 따라 위험도가 달라서 시그니처를 붙인다.
                        if ((type == "System.Reflection.Assembly" || type == "System.AppDomain") && member.StartsWith("Load"))
                            member += FirstParam(Cell(0x0A, r, 2));
                        pe.MemberRefs.Add(type + "::" + member);
                    }
                }
                for (int r = 1; r <= rows[0x1C]; r++)
                {
                    string fn = S(Cell(0x1C, r, 2));
                    int mod = Cell(0x1C, r, 3);
                    string modName = mod >= 1 && mod <= rows[0x1A] ? S(Cell(0x1A, mod, 0)) : "?";
                    pe.NativeImports.Add(modName + "!" + fn);
                }
                for (int r = 1; r <= rows[0x23]; r++) pe.AssemblyRefs.Add(S(Cell(0x23, r, 6)));
                if (rows[0x20] > 0) pe.AssemblyName = S(Cell(0x20, 1, 7));
                pe.ResourceCount = rows[0x28];
                for (int r = 1; r <= rows[0x28]; r++)
                    if (Cell(0x28, r, 3) == 0) pe.ResourceRows.Add(new KeyValuePair<string, int>(S(Cell(0x28, r, 2)), Cell(0x28, r, 0)));
                for (int r = 1; r <= rows[0x02]; r++) pe.DefinedNames.Add(S(Cell(0x02, r, 1)));
                for (int r = 1; r <= rows[0x06]; r++) pe.DefinedNames.Add(S(Cell(0x06, r, 3)));
            }
        }
    }
}
