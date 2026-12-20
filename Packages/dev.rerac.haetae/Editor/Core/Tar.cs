using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Haetae
{
    public sealed class TarEntry
    {
        public string Name;
        public char Type;   // '0' 파일, '5' 폴더 ...
        public long Size;
        public string LinkName;
        public bool IsFile { get { return Type == '0' || Type == '\0' || Type == '7'; } }
    }

    /// <summary>gzip으로 감싼 tar를 스트리밍으로 읽는다. 내용 전체를 메모리에 올리지 않는다.</summary>
    public static class TarReader
    {
        /// <summary>
        /// odd가 있으면, tar 도구마다 다르게 풀 수 있는 구조(링크, 끝 표시 뒤의 데이터, 이어 붙인 gzip, 크기가 다른 pax 헤더 등)를 적는다.
        /// 그런 항목도 읽을 수 있는 만큼 onEntry로 넘긴다(검사기가 못 보는 내용이 없도록).
        /// </summary>
        public static void Read(Stream raw, Action<TarEntry, BoundedStream> onEntry, List<string> odd = null)
        {
            Stream s = raw;
            bool gz = true;
            long rawStart = raw.CanSeek ? raw.Position : 0;
            // .unitypackage는 gzip이지만, 혹시 압축 없는 tar도 받아 준다.
            var peek = new byte[2];
            if (raw.CanSeek)
            {
                int n = raw.Read(peek, 0, 2);
                raw.Seek(-n, SeekOrigin.Current);
                gz = n == 2 && peek[0] == 0x1f && peek[1] == 0x8b;
            }
            var counter = new CountingStream(gz ? (Stream)new GZipStream(raw, CompressionMode.Decompress, true) : raw);
            s = counter;
            Action<string> note = m => { if (odd != null && !odd.Contains(m)) odd.Add(m); };

            var header = new byte[512];
            string longName = null, longLink = null;
            long paxSize = -1;
            int zeroBlocks = 0;
            bool ended = false;
            while (true)
            {
                int got = Fill(s, header, 512);
                if (got == 0) break;
                if (got < 512)
                {
                    // 블록 크기가 안 맞는 꼬리: 끝 표시 뒤라면 도구마다 다르게 다룰 뿐 읽을 항목은 없다.
                    if (zeroBlocks > 0 || ended) { if (!IsZero(header, got)) note(Loc.T("끝 표시 뒤에 숨겨 둔 데이터")); break; }
                    throw new EndOfStreamException(Loc.T("패키지가 중간에 잘렸습니다."));
                }
                if (IsZero(header)) { if (++zeroBlocks >= 2) ended = true; continue; }
                // 끝 표시(빈 블록 두 개) 뒤에도 내용이 있다. 이어서 읽는 도구와 멈추는 도구가 서로 다른 파일을 본다.
                bool afterEnd = ended;
                if (ended) { note(Loc.T("끝 표시 뒤에 숨겨 둔 데이터")); ended = false; }
                zeroBlocks = 0;
                if (!ChecksumOk(header))
                {
                    if (afterEnd) break;   // 끝 표시 뒤의 알 수 없는 데이터: 이미 적었다
                    throw new InvalidDataException(Loc.T("tar 헤더가 손상되었습니다."));
                }

                string name = CString(header, 0, 100);
                long size = ParseSize(header, 124);
                char type = (char)header[156];
                if (Encoding.ASCII.GetString(header, 257, 5) == "ustar")
                {
                    string prefix = CString(header, 345, 155);
                    if (prefix.Length > 0) name = prefix + "/" + name;
                }
                if (size < 0) throw new InvalidDataException(Loc.T("tar 항목 크기가 잘못되었습니다."));

                if (type == 'L' || type == 'K' || type == 'x' || type == 'g')
                {
                    if (size > 1 << 20) throw new InvalidDataException(Loc.T("tar 확장 헤더가 너무 큽니다."));
                    var buf = new byte[size];
                    if (!ReadExact(s, buf, (int)size)) break;
                    SkipPadding(s, size);
                    if (type == 'L') longName = CString(buf, 0, buf.Length);
                    else if (type == 'K') longLink = CString(buf, 0, buf.Length);
                    else
                    {
                        var pax = Pax(buf);
                        string v;
                        if (type == 'g') { if (pax.ContainsKey("path") || pax.ContainsKey("size")) note(Loc.T("모든 항목의 이름·크기를 바꾸는 전역 헤더")); }
                        else
                        {
                            if (pax.TryGetValue("path", out v)) longName = v;
                            if (pax.TryGetValue("linkpath", out v)) longLink = v;
                            long ps;
                            if (pax.TryGetValue("size", out v))
                            {
                                if (long.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ps)) paxSize = ps;
                                else throw new InvalidDataException(Loc.T("tar 항목 크기가 잘못되었습니다."));
                            }
                        }
                    }
                    continue;
                }
                if (longName != null) { name = longName; longName = null; }
                // pax 크기가 헤더 크기와 다르면, 따르는 도구와 따르지 않는 도구가 그 뒤를 전혀 다르게 읽는다. 표준(pax)을 따른다.
                if (paxSize >= 0)
                {
                    if (paxSize != size) note(Loc.T("헤더마다 크기가 다르게 적힌 항목: ") + name);
                    size = paxSize; paxSize = -1;
                }
                string link = longLink ?? CString(header, 157, 100);
                longLink = null;
                if (type != '0' && type != '\0' && type != '7' && type != '5')
                    note(Loc.T("링크나 특수 항목: ") + name + (type == '1' || type == '2' ? " → " + link : " (type " + (type < ' ' ? ((int)type).ToString() : type.ToString()) + ")"));

                var entry = new TarEntry { Name = name, Type = type, Size = size, LinkName = link };
                var body = new BoundedStream(s, size);
                onEntry(entry, body);
                body.SkipRest();
                SkipPadding(s, size);
            }

            // gzip을 여러 덩어리로 이어 붙였거나 뒤에 다른 데이터를 붙였는지: gzip 끝의 길이 값은 마지막 덩어리 하나의 길이다.
            // 덩어리가 하나뿐이면 풀어 낸 전체 길이와 같다. 런타임마다 이어진 덩어리를 읽기도, 안 읽기도 하므로 직접 확인한다.
            if (gz && raw.CanSeek && raw.Length - rawStart >= 18)
            {
                var tail = new byte[4];
                raw.Seek(raw.Length - 4, SeekOrigin.Begin);
                if (ReadExact(raw, tail, 4))
                {
                    uint isize = (uint)(tail[0] | tail[1] << 8 | tail[2] << 16 | tail[3] << 24);
                    if (isize != (uint)counter.Count) note(Loc.T("gzip을 여러 덩어리로 이어 붙였거나 뒤에 다른 데이터를 붙임"));
                }
            }
        }

        static Dictionary<string, string> Pax(byte[] buf)
        {
            var d = new Dictionary<string, string>();
            var text = Encoding.UTF8.GetString(buf);
            foreach (var line in text.Split('\n'))
            {
                int sp = line.IndexOf(' ');
                if (sp < 0) continue;
                var kv = line.Substring(sp + 1);
                int eq = kv.IndexOf('=');
                if (eq > 0) d[kv.Substring(0, eq)] = kv.Substring(eq + 1);
            }
            return d;
        }

        static void SkipPadding(Stream s, long size)
        {
            int pad = (int)((512 - (size % 512)) % 512);
            if (pad > 0) Skip(s, pad);
        }

        internal static void Skip(Stream s, long n)
        {
            var buf = new byte[81920];
            while (n > 0)
            {
                int r = s.Read(buf, 0, (int)Math.Min(buf.Length, n));
                if (r <= 0) throw new EndOfStreamException(Loc.T("패키지가 중간에 잘렸습니다."));
                n -= r;
            }
        }

        internal static bool ReadExact(Stream s, byte[] buf, int count)
        {
            int off = 0;
            while (off < count)
            {
                int r = s.Read(buf, off, count - off);
                if (r <= 0) { if (off == 0) return false; throw new EndOfStreamException(Loc.T("패키지가 중간에 잘렸습니다.")); }
                off += r;
            }
            return true;
        }

        static bool IsZero(byte[] b) { return IsZero(b, b.Length); }
        static bool IsZero(byte[] b, int n) { for (int i = 0; i < n; i++) if (b[i] != 0) return false; return true; }

        static int Fill(Stream s, byte[] buf, int count)
        {
            int off = 0;
            while (off < count) { int r = s.Read(buf, off, count - off); if (r <= 0) break; off += r; }
            return off;
        }

        static bool ChecksumOk(byte[] h)
        {
            long stored = ParseOctal(h, 148, 8);
            long sum = 0;
            for (int i = 0; i < 512; i++) sum += (i >= 148 && i < 156) ? 32 : h[i];
            return stored == sum;
        }

        static long ParseSize(byte[] h, int off)
        {
            if ((h[off] & 0x80) != 0)
            {
                long v = 0;
                for (int i = 1; i < 12; i++) v = (v << 8) | h[off + i];
                return v;
            }
            return ParseOctal(h, off, 12);
        }

        static long ParseOctal(byte[] h, int off, int len)
        {
            long v = 0;
            for (int i = off; i < off + len; i++)
            {
                byte c = h[i];
                if (c == 0 || c == ' ') { if (v != 0) break; continue; }
                if (c < '0' || c > '7') break;
                v = v * 8 + (c - '0');
            }
            return v;
        }

        static string CString(byte[] b, int off, int len)
        {
            int end = off;
            while (end < off + len && b[end] != 0) end++;
            return Encoding.UTF8.GetString(b, off, end - off);
        }
    }

    /// <summary>읽은 바이트 수를 세는 스트림 (gzip을 풀어 낸 총 길이 확인용).</summary>
    sealed class CountingStream : Stream
    {
        readonly Stream inner;
        public long Count;
        public CountingStream(Stream inner) { this.inner = inner; }
        public override int Read(byte[] buffer, int offset, int count) { int r = inner.Read(buffer, offset, count); if (r > 0) Count += r; return r; }
        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { return Count; } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }

    /// <summary>tar 항목 하나만 읽게 막아 주는 스트림.</summary>
    public sealed class BoundedStream : Stream
    {
        readonly Stream inner;
        long remaining;
        readonly long length;

        public BoundedStream(Stream inner, long length) { this.inner = inner; remaining = length; this.length = length; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (remaining <= 0) return 0;
            int r = inner.Read(buffer, offset, (int)Math.Min(count, remaining));
            if (r <= 0) throw new EndOfStreamException(Loc.T("패키지가 중간에 잘렸습니다."));
            remaining -= r;
            return r;
        }

        public byte[] ReadUpTo(long max)
        {
            long n = Math.Min(max, remaining);
            var buf = new byte[n];
            int off = 0;
            while (off < n) { int r = Read(buf, off, (int)(n - off)); if (r <= 0) break; off += r; }
            return buf;
        }

        public void SkipRest() { if (remaining > 0) { TarReader.Skip(inner, remaining); remaining = 0; } }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { return length; } }
        public override long Position { get { return length - remaining; } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }

    public sealed class TarWriter : IDisposable
    {
        readonly Stream gz;
        readonly Stream file;

        public TarWriter(string path)
        {
            file = File.Create(path);
            gz = new GZipStream(file, CompressionLevel.Fastest);
        }

        public void Add(string name, char type, Stream data, long size)
        {
            var nameBytes = Encoding.UTF8.GetBytes(name);
            if (nameBytes.Length > 99)
            {
                var ln = new byte[nameBytes.Length + 1];
                Array.Copy(nameBytes, ln, nameBytes.Length);
                WriteHeader("././@LongLink", 'L', ln.Length);
                gz.Write(ln, 0, ln.Length);
                Pad(ln.Length);
                nameBytes = Encoding.UTF8.GetBytes(name.Substring(0, Math.Min(name.Length, 99)));
            }
            WriteHeader(nameBytes, type, size);
            if (size > 0)
            {
                var buf = new byte[81920];
                long left = size;
                while (left > 0)
                {
                    int r = data.Read(buf, 0, (int)Math.Min(buf.Length, left));
                    if (r <= 0) throw new EndOfStreamException();
                    gz.Write(buf, 0, r);
                    left -= r;
                }
                Pad(size);
            }
        }

        void WriteHeader(string name, char type, long size) { WriteHeader(Encoding.UTF8.GetBytes(name), type, size); }

        void WriteHeader(byte[] name, char type, long size)
        {
            var h = new byte[512];
            Array.Copy(name, h, Math.Min(name.Length, 100));
            Octal(h, 100, 8, type == '5' ? 493 : 420); // 0755 / 0644
            Octal(h, 108, 8, 0);
            Octal(h, 116, 8, 0);
            Octal(h, 124, 12, size);
            Octal(h, 136, 12, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            for (int i = 148; i < 156; i++) h[i] = 32;
            h[156] = (byte)type;
            Encoding.ASCII.GetBytes("ustar").CopyTo(h, 257);
            h[263] = (byte)'0'; h[264] = (byte)'0';
            long sum = 0;
            foreach (var b in h) sum += b;
            Octal(h, 148, 7, sum);
            h[155] = 32;
            gz.Write(h, 0, 512);
        }

        static void Octal(byte[] h, int off, int len, long v)
        {
            var s = Convert.ToString(v, 8).PadLeft(len - 1, '0');
            Encoding.ASCII.GetBytes(s).CopyTo(h, off);
            h[off + len - 1] = 0;
        }

        void Pad(long size)
        {
            int pad = (int)((512 - (size % 512)) % 512);
            if (pad > 0) gz.Write(new byte[pad], 0, pad);
        }

        public void Dispose()
        {
            gz.Write(new byte[1024], 0, 1024);
            gz.Dispose();
            file.Dispose();
        }
    }

    public static class PackageFilter
    {
        /// <summary>excludedGuids에 속한 항목을 뺀 새 .unitypackage를 만든다. 남긴 항목 수를 돌려준다.</summary>
        public static int Write(string source, string dest, ICollection<string> excludedGuids)
        {
            // 검사기가 이해한 형태 그대로만 다시 쓴다: 이름은 GUID/항목 형태로 맞추고, 같은 항목은 첫 번째 것만,
            // 모르는 항목·링크·끝 표시 뒤의 데이터는 버린다. 그래서 걸러 낸 패키지에는 검사하지 않은 내용이 들어갈 수 없다.
            int kept = 0;
            var guids = new HashSet<string>();
            var written = new HashSet<string>();
            using (var src = File.OpenRead(source))
            using (var w = new TarWriter(dest))
            {
                TarReader.Read(src, (e, data) =>
                {
                    string guid, part;
                    if (!e.IsFile || !UnityPackageReader.Split(e.Name, out guid, out part, null)) return;
                    if (part != "pathname" && part != "asset" && part != "asset.meta" && part != "preview.png") return;
                    if (excludedGuids.Contains(guid) || !written.Add(guid + "/" + part)) return;
                    w.Add(guid + "/" + part, '0', data, e.Size);
                    if (guids.Add(guid)) kept++;
                });
            }
            return kept;
        }
    }
}
