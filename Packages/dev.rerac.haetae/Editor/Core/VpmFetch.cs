using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Haetae
{
    /// <summary>One package version from a repository listing (the newest one), as written there.</summary>
    public sealed class VccPackage
    {
        public string Repo, Name, Version, Sha, Zip;
    }

    public sealed class FetchOptions
    {
        public long MaxBytes = 256L << 20;
        public int TimeoutSeconds = 180;
        /// <summary>VCC folder: its download cache is used first, with no connection. Null to skip.</summary>
        public string VccFolder;
        /// <summary>Tests only (CLI): also allow plain http to 127.0.0.1 / ::1. The editor never sets it.</summary>
        public bool LoopbackHttpForTests;
    }

    /// <summary>
    /// Gets one VPM zip, only when the user asks, and keeps it in memory: it is never written to disk,
    /// so nothing (Unity, VCC, Windows) can load a DLL from it. Only https; no addresses on this PC or the
    /// local network (checked again after every redirect, and the checked address is the one connected to);
    /// no repository headers or tokens are sent; size and time are capped.
    /// </summary>
    public static class VpmFetch
    {
        public sealed class Got
        {
            public byte[] Zip;
            public string From;
            public bool Cached;
        }

        static readonly Regex SafeVersion = new Regex(@"^[0-9A-Za-z][0-9A-Za-z.+-]{0,63}$", RegexOptions.CultureInvariant);
        const int MaxRedirects = 5;
        const int MaxHeader = 64 << 10;

        public static Got Get(VccPackage p, FetchOptions o, Action<string> progress)
        {
            var cached = FromCache(p, o);
            if (cached != null) return cached;
            return new Got { Zip = Download(p.Zip, o, progress), From = p.Zip };
        }

        /// <summary>The zip VCC already downloaded (Repos\name\name_ver.zip or name-ver.zip). Read only.</summary>
        static Got FromCache(VccPackage p, FetchOptions o)
        {
            if (string.IsNullOrEmpty(o.VccFolder) || p.Name == null || p.Version == null) return null;
            // Names from the listing become a path only after this check: no separators, no "..".
            if (!VpmManifest.NameRx.IsMatch(p.Name) || !SafeVersion.IsMatch(p.Version) || p.Name.Contains("..") || p.Version.Contains("..")) return null;
            var dir = Path.GetFullPath(Path.Combine(o.VccFolder, "Repos"));
            foreach (var file in new[] { p.Name + "_" + p.Version + ".zip", p.Name + "-" + p.Version + ".zip" })
            {
                var full = Path.GetFullPath(Path.Combine(dir, p.Name, file));
                if (!full.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                var fi = new FileInfo(full);
                if (!fi.Exists || (fi.Attributes & FileAttributes.ReparsePoint) != 0 || fi.Length > o.MaxBytes) continue;
                return new Got { Zip = File.ReadAllBytes(full), From = full, Cached = true };
            }
            return null;
        }

        public static byte[] Download(string url, FetchOptions o, Action<string> progress)
        {
            Uri u;
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out u))
                throw new InvalidDataException(Loc.T("목록에 적힌 zip 주소가 올바르지 않습니다."));
            var sw = Stopwatch.StartNew();
            for (int hop = 0; hop <= MaxRedirects; hop++)
            {
                Check(u, o);
                int status; string location;
                var body = Request(u, o, sw, progress, out status, out location);
                if (status >= 300 && status < 400)
                {
                    Uri next;
                    if (location == null || !Uri.TryCreate(u, location.Trim(), out next))
                        throw new IOException(Loc.T("서버가 알 수 없는 곳으로 넘기려 했습니다."));
                    u = next;
                    continue;
                }
                if (status != 200) throw new IOException(Loc.T("서버가 파일을 주지 않았습니다 (HTTP ") + status + ")");
                return body;
            }
            throw new IOException(Loc.T("다른 주소로 너무 여러 번 넘겨졌습니다."));
        }

        static void Check(Uri u, FetchOptions o)
        {
            if (!string.IsNullOrEmpty(u.UserInfo)) throw new InvalidDataException(Loc.T("주소에 아이디나 비밀번호가 들어 있어서 받지 않았습니다."));
            bool https = u.Scheme == Uri.UriSchemeHttps;
            bool testHttp = o.LoopbackHttpForTests && u.Scheme == Uri.UriSchemeHttp && (u.Host == "127.0.0.1" || u.Host == "[::1]");
            if (!https && !testHttp) throw new InvalidDataException(Loc.T("https 주소만 받습니다: ") + Show(u));
        }

        /// <summary>Resolves the host and refuses if any address is on this PC or the local network.</summary>
        static IPAddress Pick(Uri u, FetchOptions o)
        {
            IPAddress lit;
            IPAddress[] all = IPAddress.TryParse(u.DnsSafeHost, out lit) ? new[] { lit } : Dns.GetHostAddresses(u.DnsSafeHost);
            if (all.Length == 0) throw new IOException(Loc.T("서버 주소를 찾지 못했습니다: ") + Show(u));
            IPAddress pick = null;
            foreach (var a in all)
            {
                bool ok = (o.LoopbackHttpForTests && IPAddress.IsLoopback(a)) || !IsInternal(a);
                if (!ok) throw new InvalidDataException(Loc.T("내 PC나 내부망 주소로는 접속하지 않습니다: ") + Show(u) + " (" + a + ")");
                if (pick == null || (pick.AddressFamily != AddressFamily.InterNetwork && a.AddressFamily == AddressFamily.InterNetwork)) pick = a;
            }
            return pick;
        }

        /// <summary>This PC, the local network, link-local, carrier NAT, multicast and other special ranges.</summary>
        public static bool IsInternal(IPAddress a)
        {
            if (a.AddressFamily == AddressFamily.InterNetworkV6 && a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            var b = a.GetAddressBytes();
            if (a.AddressFamily == AddressFamily.InterNetwork)
            {
                int x = b[0], y = b[1];
                return x == 0 || x == 10 || x == 127 || x >= 224
                    || (x == 100 && y >= 64 && y < 128) || (x == 169 && y == 254) || (x == 172 && y >= 16 && y < 32)
                    || (x == 192 && y == 168) || (x == 192 && y == 0 && b[2] == 0) || (x == 198 && (y == 18 || y == 19));
            }
            if (a.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (IPAddress.IsLoopback(a) || a.Equals(IPAddress.IPv6Any)) return true;
                if ((b[0] & 0xfe) == 0xfc) return true;                    // fc00::/7 unique local
                if (b[0] == 0xfe && (b[1] & 0x80) == 0x80) return true;    // fe80::/10 link-local, fec0::/10 site-local
                if (b[0] == 0xff) return true;                             // multicast
                bool zero96 = true; for (int i = 0; i < 12; i++) if (b[i] != 0) zero96 = false;
                bool nat64 = b[0] == 0 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b;
                for (int i = 4; nat64 && i < 12; i++) if (b[i] != 0) nat64 = false;
                if (zero96 || nat64) return IsInternal(new IPAddress(new[] { b[12], b[13], b[14], b[15] }));
                if (b[0] == 0x20 && b[1] == 0x02) return IsInternal(new IPAddress(new[] { b[2], b[3], b[4], b[5] })); // 6to4
                return false;
            }
            return true;
        }

        static byte[] Request(Uri u, FetchOptions o, Stopwatch sw, Action<string> progress, out int status, out string location)
        {
            status = 0; location = null;
            var path = u.GetComponents(UriComponents.PathAndQuery, UriFormat.UriEscaped);
            var host = u.IdnHost;
            if (path.IndexOfAny(new[] { '\r', '\n', ' ' }) >= 0 || host.IndexOfAny(new[] { '\r', '\n', ' ' }) >= 0)
                throw new InvalidDataException(Loc.T("목록에 적힌 zip 주소가 올바르지 않습니다."));
            var ip = Pick(u, o);
            if (progress != null) progress(Loc.T("연결하는 중: ") + host);

            using (var tcp = new TcpClient(ip.AddressFamily))
            {
                var ar = tcp.BeginConnect(ip, u.Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Min(20, o.TimeoutSeconds)))) throw new TimeoutException(Loc.T("서버에 연결하지 못했습니다 (시간 초과)."));
                tcp.EndConnect(ar);
                tcp.ReceiveTimeout = 30000; tcp.SendTimeout = 30000;
                Stream s = tcp.GetStream();
                SslStream ssl = null;
                try
                {
                    if (u.Scheme == Uri.UriSchemeHttps)
                    {
                        // Default certificate checks: a wrong or self-signed certificate stops here.
                        ssl = new SslStream(s, false);
                        ssl.AuthenticateAsClient(host);
                        s = ssl;
                    }
                    var hostHeader = u.IsDefaultPort ? host : host + ":" + u.Port;
                    var req = "GET " + path + " HTTP/1.1\r\nHost: " + hostHeader + "\r\nUser-Agent: Haetae-VPM-Check\r\nAccept: */*\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n";
                    var rb = Encoding.ASCII.GetBytes(req);
                    s.Write(rb, 0, rb.Length);
                    s.Flush();

                    var r = new Reader(s);
                    var statusLine = r.Line(sw, o);
                    var parts = statusLine.Split(' ');
                    if (parts.Length < 2 || !parts[0].StartsWith("HTTP/1.", StringComparison.Ordinal) || !int.TryParse(parts[1], out status))
                        throw new IOException(Loc.T("서버의 응답 형식이 올바르지 않습니다."));
                    long length = -1; bool chunked = false; int headerBytes = statusLine.Length;
                    while (true)
                    {
                        var line = r.Line(sw, o);
                        headerBytes += line.Length + 2;
                        if (headerBytes > MaxHeader) throw new IOException(Loc.T("서버의 응답 형식이 올바르지 않습니다."));
                        if (line.Length == 0) break;
                        int c = line.IndexOf(':');
                        if (c <= 0) continue;
                        var key = line.Substring(0, c).Trim().ToLowerInvariant();
                        var val = line.Substring(c + 1).Trim();
                        if (key == "location") location = val;
                        else if (key == "content-length") { long l; if (!long.TryParse(val, out l) || l < 0) throw new IOException(Loc.T("서버의 응답 형식이 올바르지 않습니다.")); length = l; }
                        else if (key == "transfer-encoding" && val.ToLowerInvariant().Contains("chunked")) chunked = true;
                    }
                    if (status >= 300 && status < 400) return null;
                    if (status != 200) return null;
                    if (length > o.MaxBytes) throw new IOException(TooBig(o));

                    var ms = new MemoryStream();
                    if (chunked)
                    {
                        while (true)
                        {
                            var sizeLine = r.Line(sw, o);
                            int semi = sizeLine.IndexOf(';');
                            if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                            long n;
                            if (!long.TryParse(sizeLine.Trim(), System.Globalization.NumberStyles.AllowHexSpecifier, null, out n) || n < 0)
                                throw new IOException(Loc.T("서버의 응답 형식이 올바르지 않습니다."));
                            if (n == 0) break;
                            if (ms.Length + n > o.MaxBytes) throw new IOException(TooBig(o));
                            r.Copy(ms, n, sw, o, progress);
                            r.Line(sw, o);
                        }
                    }
                    else if (length >= 0) r.Copy(ms, length, sw, o, progress, length);
                    else r.CopyToEnd(ms, sw, o, progress);
                    return ms.ToArray();
                }
                finally
                {
                    if (ssl != null) ssl.Dispose();
                }
            }
        }

        static string TooBig(FetchOptions o)
        {
            return Loc.T("파일이 너무 큽니다 (") + (o.MaxBytes >> 20) + Loc.T("MB까지만 받습니다).");
        }

        static void Deadline(Stopwatch sw, FetchOptions o)
        {
            if (sw.Elapsed.TotalSeconds > o.TimeoutSeconds) throw new TimeoutException(Loc.T("시간이 너무 오래 걸려 받기를 멈췄습니다."));
        }

        /// <summary>Small buffered reader for the response: header lines, then a counted body.</summary>
        sealed class Reader
        {
            readonly Stream s;
            readonly byte[] buf = new byte[81920];
            int pos, len;
            public Reader(Stream s) { this.s = s; }

            bool Fill(Stopwatch sw, FetchOptions o)
            {
                Deadline(sw, o);
                pos = 0;
                len = s.Read(buf, 0, buf.Length);
                return len > 0;
            }

            public string Line(Stopwatch sw, FetchOptions o)
            {
                var sb = new StringBuilder();
                while (true)
                {
                    if (pos >= len && !Fill(sw, o)) throw new IOException(Loc.T("서버가 응답 도중에 연결을 끊었습니다."));
                    byte b = buf[pos++];
                    if (b == '\n') break;
                    if (b != '\r') sb.Append((char)b);
                    if (sb.Length > 8192) throw new IOException(Loc.T("서버의 응답 형식이 올바르지 않습니다."));
                }
                return sb.ToString();
            }

            /// <summary>total: the whole body's size when the server said it (Content-Length), so progress can say "36 / 120 MB"; -1 when unknown (chunks).</summary>
            public void Copy(MemoryStream ms, long n, Stopwatch sw, FetchOptions o, Action<string> progress, long total = -1)
            {
                long next = ms.Length + (1 << 20);
                while (n > 0)
                {
                    if (pos >= len && !Fill(sw, o)) throw new IOException(Loc.T("서버가 응답 도중에 연결을 끊었습니다."));
                    int k = (int)Math.Min(n, len - pos);
                    ms.Write(buf, pos, k); pos += k; n -= k;
                    if (ms.Length > o.MaxBytes) throw new IOException(TooBig(o));
                    if (progress != null && ms.Length >= next) { progress(Loc.T("받는 중: ") + (ms.Length >> 20) + (total > 0 ? " / " + Math.Max(1, (total + (1 << 19)) >> 20) : "") + " MB"); next = ms.Length + (1 << 20); }
                }
            }

            public void CopyToEnd(MemoryStream ms, Stopwatch sw, FetchOptions o, Action<string> progress)
            {
                long next = ms.Length + (1 << 20);
                while (true)
                {
                    if (pos >= len && !Fill(sw, o)) return;
                    ms.Write(buf, pos, len - pos); pos = len;
                    if (ms.Length > o.MaxBytes) throw new IOException(TooBig(o));
                    if (progress != null && ms.Length >= next) { progress(Loc.T("받는 중: ") + (ms.Length >> 20) + " MB"); next = ms.Length + (1 << 20); }
                }
            }
        }

        static string Show(Uri u)
        {
            var t = u.GetLeftPart(UriPartial.Path);
            return t.Length > 120 ? t.Substring(0, 120) + "…" : t;
        }

        public static string Sha256Hex(byte[] data)
        {
            using (var h = SHA256.Create())
            {
                var d = h.ComputeHash(data);
                var sb = new StringBuilder(64);
                foreach (var x in d) sb.Append(x.ToString("x2"));
                return sb.ToString();
            }
        }

        /// <summary>Static check of the zip, plus where it came from and whether it is the file the listing names.</summary>
        public static ScanReport Check(VccPackage p, Got g)
        {
            var report = Scanner.ScanZipBytes(g.Zip, VccAudit.Show(p.Name) + " " + VccAudit.Show(p.Version));
            var top = new System.Collections.Generic.List<Finding>();
            var sha = Sha256Hex(g.Zip);
            var want = (p.Sha ?? "").Trim().ToLowerInvariant();
            string from = g.Cached ? Loc.T("VCC가 받아 둔 파일을 읽었습니다. 인터넷에는 접속하지 않았습니다.\n") + g.From
                                   : Loc.T("목록에 적힌 주소에서 받아 메모리에서만 검사했습니다. 디스크에 저장하지 않았습니다.\n") + VccAudit.Show(g.From);
            if (want.Length > 0 && want != sha)
                top.Add(Make("vcc.fetch.sha", Severity.High, Loc.T("목록의 해시와 받은 파일이 다름"),
                    Loc.T("목록에 적힌 해시(zipSHA256)와 실제 파일이 다릅니다. 파일이 나중에 바뀌었거나, 서버가 받는 쪽에 따라 다른 파일을 주고 있을 수 있습니다. 원인을 알기 전에는 설치하지 않는 것이 좋습니다.")
                    + "\n" + Loc.T("목록: ") + VccAudit.Show(want) + "\n" + Loc.T("파일: ") + sha));
            else if (want.Length == 0 && !g.Cached)
                top.Add(Make("vcc.fetch.nosha", Severity.Medium, Loc.T("해시가 없어 같은 파일인지 장담할 수 없음"),
                    Loc.T("목록에 해시(zipSHA256)가 없습니다. 서버가 Haetae와 VCC에 서로 다른 파일을 주거나 나중에 파일을 바꿔도 알 수 없어서, 이 결과가 실제로 설치될 파일의 결과라고 장담할 수 없습니다.")));
            if (report.IsVpm && !string.IsNullOrEmpty(report.VpmName) && report.VpmName != p.Name)
                top.Add(Make("vcc.fetch.name", Severity.High, Loc.T("zip 안의 패키지 이름이 목록과 다름"),
                    Loc.T("목록에는 ") + VccAudit.Show(p.Name) + Loc.T("(으)로 올라와 있지만, zip 안의 package.json은 ") + VccAudit.Show(report.VpmName) + Loc.T("입니다. 다른 패키지인 척하는 것일 수 있습니다.")));
            else if (report.IsVpm && !string.IsNullOrEmpty(report.VpmVersion) && report.VpmVersion != p.Version)
                top.Add(Make("vcc.fetch.version", Severity.Medium, Loc.T("zip 안의 버전이 목록과 다름"),
                    Loc.T("목록에는 ") + VccAudit.Show(p.Version) + Loc.T(", zip 안의 package.json에는 ") + VccAudit.Show(report.VpmVersion) + Loc.T("(으)로 적혀 있습니다.")));
            top.Add(Make("vcc.fetch.from", Severity.Info,
                want.Length > 0 && want == sha ? Loc.T("목록의 해시와 같은 파일") : g.Cached ? Loc.T("VCC가 받아 둔 파일") : Loc.T("받은 곳"), from));
            report.PackageFindings.InsertRange(0, top);
            return report;
        }

        static Finding Make(string rule, Severity s, string title, string detail)
        {
            return new Finding { RuleId = rule, Severity = s, Category = Category.Other, Title = title, Detail = detail };
        }
    }
}
