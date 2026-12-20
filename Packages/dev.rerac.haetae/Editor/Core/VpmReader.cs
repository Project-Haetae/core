using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Haetae
{
    /// <summary>
    /// VPM(VCC) 패키지 zip을 .unitypackage와 같은 항목 목록으로 읽는다.
    /// 압축 해제는 전부 메모리에서, 정해 둔 크기 안에서만 한다. 디스크에는 아무것도 풀지 않는다.
    /// zip 라이브러리를 쓰지 않고 직접 읽는 이유: 크기 제한을 확실히 걸고,
    /// "검사기가 보는 파일과 설치 도구가 푸는 파일이 다른" zip 속임수(이름 중복, 헤더 불일치)를 잡기 위해서.
    /// </summary>
    public static class VpmReader
    {
        const int MaxEntries = 20000;
        const long FirstPassCap = 1 << 20;      // 일반 파일은 앞부분만
        const long FullCap = 256L << 20;        // 스크립트·DLL 등은 전체
        const long TotalBudget = 1L << 30;      // 압축 폭탄 방지: 풀어 볼 총량

        public static bool LooksLikeZip(string path)
        {
            try
            {
                using (var s = File.OpenRead(path))
                {
                    var b = new byte[4];
                    return s.Read(b, 0, 4) == 4 && b[0] == 'P' && b[1] == 'K' && b[2] == 3 && b[3] == 4;
                }
            }
            catch { return false; }
        }

        sealed class Entry
        {
            public string Name;
            public ushort Flags, Method;
            public long CSize, USize, LocalOffset;
        }

        public static void Read(string path, ScanReport report)
        {
            using (var s = File.OpenRead(path)) Read(s, report);
        }

        /// <summary>Reads a VPM zip from a seekable stream (a file, or a download kept in memory).</summary>
        public static void Read(Stream s, ScanReport report)
        {
            {
                var entries = ReadDirectory(s);
                var found = new List<Finding>();

                // 이름 중복: 검사기와 설치 도구가 서로 다른 쪽을 볼 수 있다.
                var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in entries) { int n; seen.TryGetValue(Norm(e.Name), out n); seen[Norm(e.Name)] = n + 1; }
                var dups = new List<string>();
                foreach (var kv in seen) if (kv.Value > 1 && dups.Count < 8) dups.Add("· " + kv.Key);
                if (dups.Count > 0)
                    found.Add(new Finding
                    {
                        RuleId = "zip.duplicate", Severity = Severity.High, Category = Category.Obfuscation,
                        Title = Loc.T("같은 이름의 파일이 여러 번 들어 있음"),
                        Detail = Loc.T("설치할 때 어느 쪽이 쓰일지 알 수 없습니다. 검사를 피하려는 zip 속임수에 쓰이는 방법이라, 모든 사본을 따로 검사했습니다.\n") + string.Join("\n", dups.ToArray()),
                    });

                // Windows에 풀면 다른 이름이 되는 항목('A.cs.', 'a//b' 등): 검사기에 보이는 파일 종류와 실제로 생기는 파일이 다를 수 있다.
                var odd = new List<string>();
                foreach (var e in entries)
                {
                    var l = Light(e.Name).TrimEnd('/');
                    if (l != Norm(e.Name).TrimEnd('/') && odd.Count < 8) odd.Add("· " + e.Name);
                }
                if (odd.Count > 0)
                    found.Add(new Finding
                    {
                        RuleId = "zip.oddname", Severity = Severity.High, Category = Category.Obfuscation,
                        Title = Loc.T("모양을 바꿔 적은 파일 이름"),
                        Detail = Loc.T("이름 끝의 점·공백이나 빈 폴더 이름이 들어 있습니다. Windows는 이것을 지우고 다른 이름으로 만듭니다. 검사는 실제로 생길 이름을 기준으로 했습니다.\n") + string.Join("\n", odd.ToArray()),
                    });

                // package.json 위치: 보통 맨 위. 폴더 하나로 감싼 zip이면 그 안을 기준으로 삼는다.
                string root = null;
                foreach (var e in entries)
                {
                    var n = Norm(e.Name);
                    if (n.Equals("package.json", StringComparison.OrdinalIgnoreCase)) { root = ""; break; }
                    if (n.EndsWith("/package.json", StringComparison.OrdinalIgnoreCase))
                    {
                        var dir = n.Substring(0, n.Length - "package.json".Length);
                        if (root == null || dir.Length < root.Length) root = dir;
                    }
                }

                long budget = TotalBudget;
                byte[] manifest = null;
                var byPath = new Dictionary<string, PackageItem>(StringComparer.OrdinalIgnoreCase);
                var metas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var items = new List<PackageItem>();
                var unreadable = new List<string>();
                var mismatch = new List<string>();

                int index = 0;
                foreach (var e in entries)
                {
                    var n = Norm(e.Name);
                    index++;
                    if (n.Length == 0 || n.EndsWith("/")) continue;

                    string local;
                    long dataStart = DataStart(s, e, out local);
                    if (!string.Equals(Norm(local), n, StringComparison.Ordinal) && mismatch.Count < 8) mismatch.Add("· " + n + "  ≠  " + Norm(local));

                    bool isMeta = n.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);
                    if ((e.Flags & 1) != 0 || (e.Method != 0 && e.Method != 8))
                    {
                        if (unreadable.Count < 8) unreadable.Add("· " + n + ((e.Flags & 1) != 0 ? Loc.T(" (암호)") : " (method " + e.Method + ")"));
                        if (!isMeta) items.Add(MakeItem(n, root, e.USize, null, false, index));
                        continue;
                    }

                    if (isMeta)
                    {
                        bool metaEnd;
                        var text = Encoding.UTF8.GetString(Inflate(s, e, dataStart, 256 * 1024, ref budget, out metaEnd));
                        metas[n.Substring(0, n.Length - 5)] = text;
                        continue;
                    }

                    bool full = NeedsFull(n);
                    bool ended;
                    var data = Inflate(s, e, dataStart, full ? FullCap : FirstPassCap, ref budget, out ended);
                    if (!full && !ended && data.Length >= 2 && data[0] == 'M' && data[1] == 'Z')
                        data = Inflate(s, e, dataStart, FullCap, ref budget, out ended);
                    if (ended && data.LongLength != e.USize && mismatch.Count < 8)
                        mismatch.Add("· " + n + Loc.T(": 적힌 크기 ") + e.USize + Loc.T(" / 실제 ") + data.LongLength);
                    var it = MakeItem(n, root, ended ? data.LongLength : Math.Max(e.USize, data.LongLength), data, ended, index);
                    items.Add(it);
                    if (root != null && n.Equals(root + "package.json", StringComparison.OrdinalIgnoreCase)) manifest = data;
                    if (!byPath.ContainsKey(n)) byPath[n] = it;
                }

                // .meta 짝 맞추기. 파일 없이 .meta만 있으면 폴더.
                foreach (var kv in metas)
                {
                    PackageItem it;
                    if (byPath.TryGetValue(kv.Key, out it)) { it.HasMeta = true; it.Meta = kv.Value; var g = Guid(kv.Value); if (g != null) it.Guid = g; }
                    else
                    {
                        var folder = MakeItem(kv.Key, root, 0, null, true, 0);
                        folder.HasAsset = false; folder.HasMeta = true; folder.Meta = kv.Value;
                        var g = Guid(kv.Value); if (g != null) folder.Guid = g;
                        items.Add(folder);
                    }
                }

                if (mismatch.Count > 0)
                    found.Add(new Finding
                    {
                        RuleId = "zip.mismatch", Severity = Severity.High, Category = Category.Obfuscation,
                        Title = Loc.T("zip 안의 파일 정보가 앞뒤로 다름"),
                        Detail = Loc.T("zip 목록에 적힌 이름·크기가 실제 데이터와 다릅니다. 압축 프로그램마다 다른 파일을 풀게 만드는 속임수입니다.\n") + string.Join("\n", mismatch.ToArray()),
                    });
                if (unreadable.Count > 0)
                    found.Add(new Finding
                    {
                        RuleId = "zip.unreadable", Severity = Severity.Medium, Category = Category.Other,
                        Title = Loc.T("열어 보지 못한 파일"),
                        Detail = Loc.T("암호가 걸렸거나 흔하지 않은 방식으로 압축되어 내용을 검사하지 못했습니다.\n") + string.Join("\n", unreadable.ToArray()),
                    });

                report.IsVpm = true;
                report.Items.AddRange(items);
                foreach (var it in items) report.TotalBytes += it.Size;
                found.AddRange(VpmManifest.Check(manifest, root, report));
                report.PackageFindings.AddRange(found);
            }
        }

        /// <summary>Windows에 풀렸을 때의 이름: 'A.cs.'·'A.cs '는 'A.cs', 'a//b'·'a/./b'는 'a/b'가 된다. 폴더 항목의 끝 '/'는 남긴다.</summary>
        static string Norm(string n)
        {
            bool up;
            var c = UnityPackageReader.WindowsPath(n, out up);
            return n.EndsWith("/") || n.EndsWith("\\") ? c + "/" : c;
        }

        static string Light(string n)
        {
            n = n.Replace('\\', '/');
            while (n.StartsWith("./")) n = n.Substring(2);
            return n;
        }

        static bool NeedsFull(string n)
        {
            var ext = Path.GetExtension(n.TrimEnd('.', ' ')).ToLowerInvariant();
            switch (ext)
            {
                case ".cs": case ".js": case ".boo": case ".dll": case ".winmd": case ".unitypackage": case ".rsp": case ".asmdef": case ".asmref": case ".json":
                    return true;
            }
            return Rules.ExecutableExtensions.Contains(ext) || Rules.NativeExtensions.Contains(ext);
        }

        static PackageItem MakeItem(string n, string root, long size, byte[] data, bool complete, int index)
        {
            return new PackageItem
            {
                Guid = "zip:" + index + ":" + n,   // 항목마다 다르게(이름 중복 대비). .meta가 있으면 첫 사본만 진짜 GUID로 바뀐다
                Path = InstallPath(n, root),
                Size = size,
                HasAsset = true,
                Content = data,
                ContentComplete = complete,
            };
        }

        /// <summary>설치되면 놓일 경로. 이름은 package.json을 읽은 뒤 채운다(그 전엔 자리 표시).</summary>
        internal const string NamePlaceholder = "\u0001name\u0001";
        static string InstallPath(string n, string root)
        {
            if (root != null && n.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return "Packages/" + NamePlaceholder + "/" + n.Substring(root.Length);
            return n; // package.json 바깥: 경로 검사가 "일반적이지 않은 위치"로 잡는다
        }

        static string Guid(string meta)
        {
            var m = Regex.Match(meta, @"(?m)^guid:\s*([0-9a-fA-F]{32})\s*$");
            return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
        }

        // ───────────── zip 구조 ─────────────

        static List<Entry> ReadDirectory(Stream s)
        {
            long len = s.Length;
            if (len < 22) throw new InvalidDataException(Loc.T("zip 파일이 너무 짧습니다."));
            int tail = (int)Math.Min(len, 22 + 65535);
            var buf = new byte[tail];
            s.Seek(len - tail, SeekOrigin.Begin);
            ReadAll(s, buf, tail);
            int eocd = -1;
            for (int i = tail - 22; i >= 0; i--)
                if (buf[i] == 'P' && buf[i + 1] == 'K' && buf[i + 2] == 5 && buf[i + 3] == 6) { eocd = i; break; }
            if (eocd < 0) throw new InvalidDataException(Loc.T("zip 목록을 찾지 못했습니다."));

            long count = U16(buf, eocd + 10);
            long cdSize = U32(buf, eocd + 12), cdOffset = U32(buf, eocd + 16);
            if (count == 0xFFFF || cdOffset == 0xFFFFFFFF || cdSize == 0xFFFFFFFF)
            {
                // ZIP64: 작은 zip이라도 이 형식으로 쓰는 도구가 있다. 바로 앞의 locator가 ZIP64 목록 끝을 가리킨다.
                int loc = eocd - 20;
                if (loc < 0 || U32(buf, loc) != 0x07064b50) throw new InvalidDataException(Loc.T("zip 목록을 찾지 못했습니다."));
                long rec = U64(buf, loc + 8);
                if (rec < 0 || rec + 56 > len) throw new InvalidDataException(Loc.T("zip 목록 위치가 잘못되었습니다."));
                var z = new byte[56];
                s.Seek(rec, SeekOrigin.Begin);
                ReadAll(s, z, 56);
                if (U32(z, 0) != 0x06064b50) throw new InvalidDataException(Loc.T("zip 목록을 찾지 못했습니다."));
                count = U64(z, 32); cdSize = U64(z, 40); cdOffset = U64(z, 48);
            }
            if (count < 0 || count > MaxEntries) throw new InvalidDataException(Loc.T("zip 안의 항목이 너무 많습니다."));
            if (cdOffset < 0 || cdSize < 0) throw new InvalidDataException(Loc.T("zip 목록 위치가 잘못되었습니다."));
            if (cdOffset + cdSize > len || cdSize > 64L << 20) throw new InvalidDataException(Loc.T("zip 목록 위치가 잘못되었습니다."));

            var cd = new byte[cdSize];
            s.Seek(cdOffset, SeekOrigin.Begin);
            ReadAll(s, cd, (int)cdSize);
            var list = new List<Entry>();
            int p = 0;
            for (int i = 0; i < count; i++)
            {
                if (p + 46 > cd.Length || U32(cd, p) != 0x02014b50) throw new InvalidDataException(Loc.T("zip 목록이 손상되었습니다."));
                var e = new Entry
                {
                    Flags = (ushort)U16(cd, p + 8), Method = (ushort)U16(cd, p + 10),
                    CSize = U32(cd, p + 20), USize = U32(cd, p + 24), LocalOffset = U32(cd, p + 42),
                };
                int nl = U16(cd, p + 28), xl = U16(cd, p + 30), cl = U16(cd, p + 32);
                if (p + 46 + nl > cd.Length) throw new InvalidDataException(Loc.T("zip 목록이 손상되었습니다."));
                if (p + 46 + nl + xl > cd.Length) throw new InvalidDataException(Loc.T("zip 목록이 손상되었습니다."));
                e.Name = Encoding.UTF8.GetString(cd, p + 46, nl);
                if (e.CSize == 0xFFFFFFFF || e.USize == 0xFFFFFFFF || e.LocalOffset == 0xFFFFFFFF)
                {
                    // ZIP64 추가 정보(0x0001): 0xFFFFFFFF로 적힌 값만, 원래 크기 → 압축 크기 → 위치 순서로 들어 있다.
                    int x = p + 46 + nl, xe = x + xl;
                    bool got = false;
                    while (x + 4 <= xe)
                    {
                        int id = U16(cd, x), sz = U16(cd, x + 2);
                        if (x + 4 + sz > xe) break;
                        if (id == 1)
                        {
                            int q = x + 4, qe = q + sz;
                            if (e.USize == 0xFFFFFFFF && q + 8 <= qe) { e.USize = U64(cd, q); q += 8; }
                            if (e.CSize == 0xFFFFFFFF && q + 8 <= qe) { e.CSize = U64(cd, q); q += 8; }
                            if (e.LocalOffset == 0xFFFFFFFF && q + 8 <= qe) { e.LocalOffset = U64(cd, q); q += 8; }
                            got = true;
                            break;
                        }
                        x += 4 + sz;
                    }
                    if (!got || e.USize < 0 || e.CSize < 0 || e.LocalOffset < 0 || e.CSize == 0xFFFFFFFF || e.LocalOffset == 0xFFFFFFFF)
                        throw new InvalidDataException(Loc.T("zip 목록이 손상되었습니다."));
                }
                list.Add(e);
                p += 46 + nl + xl + cl;
            }
            return list;
        }

        static long DataStart(Stream s, Entry e, out string localName)
        {
            var h = new byte[30];
            if (e.LocalOffset + 30 > s.Length) throw new InvalidDataException(Loc.T("zip 항목 위치가 잘못되었습니다."));
            s.Seek(e.LocalOffset, SeekOrigin.Begin);
            ReadAll(s, h, 30);
            if (U32(h, 0) != 0x04034b50) throw new InvalidDataException(Loc.T("zip 항목 헤더가 손상되었습니다."));
            int nl = U16(h, 26), xl = U16(h, 28);
            var nb = new byte[nl];
            ReadAll(s, nb, nl);
            localName = Encoding.UTF8.GetString(nb);
            long start = e.LocalOffset + 30 + nl + xl;
            if (start + e.CSize > s.Length) throw new InvalidDataException(Loc.T("zip 항목이 중간에 잘렸습니다."));
            return start;
        }

        // 선언된 크기(USize)는 믿지 않는다: 실제로 풀리는 만큼, cap까지 읽는다.
        static byte[] Inflate(Stream s, Entry e, long start, long cap, ref long budget, out bool ended)
        {
            long want = cap;
            s.Seek(start, SeekOrigin.Begin);
            var bounded = new BoundedStream(s, e.CSize);
            Stream src = e.Method == 8 ? (Stream)new DeflateStream(bounded, CompressionMode.Decompress, true) : bounded;
            var ms = new MemoryStream();
            var buf = new byte[81920];
            long got = 0;
            try
            {
                ended = false;
                while (true)
                {
                    if (got >= want) { ended = src.Read(buf, 0, 1) <= 0; break; }
                    if (got >= budget) throw new InvalidDataException(Loc.T("풀었을 때 크기가 너무 큰 zip입니다 (압축 폭탄일 수 있음)."));
                    int r = src.Read(buf, 0, (int)Math.Min(buf.Length, want - got));
                    if (r <= 0) { ended = true; break; }
                    ms.Write(buf, 0, r); got += r;
                }
            }
            finally { if (src != bounded) src.Dispose(); }
            budget -= got;
            return ms.ToArray();
        }

        static void ReadAll(Stream s, byte[] b, int n)
        {
            int off = 0;
            while (off < n) { int r = s.Read(b, off, n - off); if (r <= 0) throw new EndOfStreamException(Loc.T("zip이 중간에 잘렸습니다.")); off += r; }
        }
        static int U16(byte[] b, int o) { return b[o] | (b[o + 1] << 8); }
        static long U32(byte[] b, int o) { return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24)); }
        static long U64(byte[] b, int o) { ulong v = BitConverter.ToUInt64(b, o); return v > long.MaxValue ? -1 : (long)v; } // 2^63 이상은 잘못된 값(-1)
    }
}
