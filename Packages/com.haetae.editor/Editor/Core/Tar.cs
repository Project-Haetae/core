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
        public bool IsFile { get { return Type == '0' || Type == '\0' || Type == '7'; } }
    }

    /// <summary>gzip으로 감싼 tar를 스트리밍으로 읽는다. 내용 전체를 메모리에 올리지 않는다.</summary>
    public static class TarReader
    {
        public static void Read(Stream raw, Action<TarEntry, BoundedStream> onEntry)
        {
            Stream s = raw;
            // .unitypackage는 gzip이지만, 혹시 압축 없는 tar도 받아 준다.
            var peek = new byte[2];
            if (raw.CanSeek)
            {
                int n = raw.Read(peek, 0, 2);
                raw.Seek(-n, SeekOrigin.Current);
                if (n == 2 && peek[0] == 0x1f && peek[1] == 0x8b) s = new GZipStream(raw, CompressionMode.Decompress, true);
            }
            else s = new GZipStream(raw, CompressionMode.Decompress, true);

            var header = new byte[512];
            string longName = null;
            int zeroBlocks = 0;
            while (true)
            {
                if (!ReadExact(s, header, 512)) break;
                if (IsZero(header)) { if (++zeroBlocks >= 2) break; continue; }
                zeroBlocks = 0;
                if (!ChecksumOk(header)) throw new InvalidDataException(Loc.T("tar 헤더가 손상되었습니다."));

                string name = CString(header, 0, 100);
                long size = ParseSize(header, 124);
                char type = (char)header[156];
                if (Encoding.ASCII.GetString(header, 257, 5) == "ustar")
                {
                    string prefix = CString(header, 345, 155);
                    if (prefix.Length > 0) name = prefix + "/" + name;
                }
                if (size < 0) throw new InvalidDataException(Loc.T("tar 항목 크기가 잘못되었습니다."));

                if (type == 'L' || type == 'x' || type == 'g')
                {
                    if (size > 1 << 20) throw new InvalidDataException(Loc.T("tar 확장 헤더가 너무 큽니다."));
                    var buf = new byte[size];
                    if (!ReadExact(s, buf, (int)size)) break;
                    SkipPadding(s, size);
                    if (type == 'L') longName = CString(buf, 0, buf.Length);
                    else if (type == 'x') { var p = PaxPath(buf); if (p != null) longName = p; }
                    continue;
                }
                if (longName != null) { name = longName; longName = null; }

                var entry = new TarEntry { Name = name, Type = type, Size = size };
                var body = new BoundedStream(s, size);
                onEntry(entry, body);
                body.SkipRest();
                SkipPadding(s, size);
            }
        }

        static string PaxPath(byte[] buf)
        {
            var text = Encoding.UTF8.GetString(buf);
            foreach (var line in text.Split('\n'))
            {
                int sp = line.IndexOf(' ');
                if (sp < 0) continue;
                var kv = line.Substring(sp + 1);
                if (kv.StartsWith("path=")) return kv.Substring(5);
            }
            return null;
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

        static bool IsZero(byte[] b) { foreach (var x in b) if (x != 0) return false; return true; }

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
            int kept = 0;
            var guids = new HashSet<string>();
            using (var src = File.OpenRead(source))
            using (var w = new TarWriter(dest))
            {
                TarReader.Read(src, (e, data) =>
                {
                    var name = UnityPackageReader.NormalizeEntryName(e.Name);
                    int slash = name.IndexOf('/');
                    var guid = slash < 0 ? name : name.Substring(0, slash);
                    if (excludedGuids.Contains(guid)) return;
                    if (!e.IsFile && e.Type != '5') return;
                    w.Add(name, e.IsFile ? '0' : '5', data, e.IsFile ? e.Size : 0);
                    if (guids.Add(guid)) kept++;
                });
            }
            return kept;
        }
    }
}
