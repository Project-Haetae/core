using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Haetae
{
    /// <summary>.unitypackage(tar.gz)를 GUID 단위 항목으로 묶는다.</summary>
    public static class UnityPackageReader
    {
        // 1차로 읽을 때 각 파일에서 담아 둘 최대 크기. 스크립트는 거의 다 이 안에 들어온다.
        const long FirstPassCap = 1 << 20;
        // 전체 내용이 필요한 종류(스크립트, DLL, 중첩 패키지)의 상한.
        const long FullCap = 256L << 20;
        // 하드 링크로 다른 항목의 내용을 가리키는 asset·pathname: 개수와 그렇게 읽는 총량의 상한(링크로 메모리를 부풀리지 못하게).
        const int MaxLinks = 64;
        const long LinkBudget = 256L << 20;

        sealed class Link { public PackageItem Item; public string Part; public bool Filled; }

        /// <summary>Unity가 내보내는 .unitypackage에 들어 있는 항목 이름. 이 밖의 것은 만든 사람이 일부러 넣은 것이다.</summary>
        static readonly string[] KnownParts = { "pathname", "asset", "asset.meta", "preview.png" };

        public static List<PackageItem> Read(Stream stream, Func<Stream> reopen, out long totalBytes)
        {
            return Read(stream, reopen, out totalBytes, null);
        }

        /// <summary>
        /// odd: 압축을 푸는 도구마다 다르게 풀 수 있는 구조. 검사기가 보는 파일과 Unity가 가져오는 파일이 달라질 수 있으므로
        /// 하나라도 있으면 위험으로 알린다. 그런 항목의 내용도 이름을 Windows가 쓰는 형태로 맞춰 모두 검사한다.
        /// </summary>
        public static List<PackageItem> Read(Stream stream, Func<Stream> reopen, out long totalBytes, List<string> odd)
        {
            var byGuid = new Dictionary<string, PackageItem>();
            var order = new List<string>();
            var copies = new Dictionary<string, PackageItem>();   // 같은 GUID의 asset이 두 번 이상: "guid#n"
            var seenParts = new Dictionary<string, int>();
            long total = 0;
            Action<string> note = m => { if (odd != null && !odd.Contains(m)) odd.Add(m); };

            Func<string, PackageItem> get = g =>
            {
                PackageItem it;
                if (!byGuid.TryGetValue(g, out it)) { it = new PackageItem { Guid = g }; byGuid[g] = it; order.Add(g); }
                return it;
            };

            // 하드 링크: 'guid/asset'이 다른 항목(대상)을 가리키면, 링크를 따르는 도구는 대상의 내용을 그 GUID의 파일로 꺼낸다.
            // 대상 이름 → 그 내용을 받을 항목. 2차에서 대상을 만나면 내용을 채워 따로 검사한다.
            var links = new Dictionary<string, List<Link>>(StringComparer.OrdinalIgnoreCase);
            int linkCount = 0;

            TarReader.Read(stream, (e, data) =>
            {
                if (e.Type == '1' && linkCount < MaxLinks)
                {
                    string lg, lp;
                    bool esc;
                    var target = WindowsPath(e.LinkName ?? "", out esc);
                    if (!esc && target.Length > 0 && Split(e.Name, out lg, out lp, null) && (lp == "asset" || lp == "pathname"))
                    {
                        var main = get(lg);
                        var l = new Link { Part = lp, Item = main };
                        if (lp == "asset")
                        {
                            // 어느 쪽이 쓰일지 알 수 없으므로 링크로 가리킨 내용은 항상 따로 검사한다
                            l.Item = new PackageItem { Guid = lg, HasAsset = true, Content = new byte[0] };
                            copies[lg + "#link" + linkCount] = l.Item;
                        }
                        List<Link> list;
                        if (!links.TryGetValue(target, out list)) links[target] = list = new List<Link>();
                        list.Add(l);
                        linkCount++;
                    }
                }
                if (!e.IsFile) return;
                total += e.Size;
                string guid, part;
                if (!Split(e.Name, out guid, out part, note)) return;
                int n;
                seenParts.TryGetValue(guid + "/" + part, out n);
                seenParts[guid + "/" + part] = n + 1;
                if (n > 0) note(Loc.T("같은 항목이 여러 번 들어 있음: ") + guid + "/" + part);
                var item = get(guid);
                switch (part)
                {
                    case "pathname":
                        var text = Encoding.UTF8.GetString(data.ReadUpTo(64 * 1024));
                        int nl = text.IndexOfAny(new[] { '\n', '\r' });
                        var path = (nl < 0 ? text : text.Substring(0, nl)).Trim();
                        // 첫 번째 것을 쓴다(걸러 낸 패키지를 만들 때도 첫 번째 것만 남긴다).
                        if (item.Path == null) item.Path = path;
                        else if (item.Path != path) note(Loc.T("한 항목에 경로가 여러 개: ") + item.Path + " / " + path);
                        break;
                    case "asset":
                        // 두 번째 사본부터는 따로 검사한다(어느 쪽이 쓰일지 알 수 없다).
                        var target = item;
                        if (n > 0) { target = new PackageItem { Guid = guid }; copies[guid + "#" + n] = target; }
                        target.HasAsset = true;
                        target.Size = e.Size;
                        target.Content = data.ReadUpTo(FirstPassCap);
                        target.ContentComplete = target.Content.LongLength == e.Size;
                        break;
                    case "asset.meta":
                        if (item.HasMeta) break;
                        item.HasMeta = true;
                        item.Meta = Encoding.UTF8.GetString(data.ReadUpTo(256 * 1024));
                        break;
                }
            }, odd);

            var items = new List<PackageItem>();
            foreach (var g in order)
            {
                var it = byGuid[g];
                if (it.Path == null) it.Path = "";
                items.Add(it);
            }
            foreach (var kv in copies)
            {
                var main = byGuid[kv.Value.Guid];
                kv.Value.Path = main.Path; kv.Value.HasMeta = main.HasMeta; kv.Value.Meta = main.Meta;
                items.Add(kv.Value);
            }

            // 2차: 전체 내용이 필요한데 1차에서 잘린 항목만 다시 읽는다.
            var need = new Dictionary<string, PackageItem>();
            foreach (var g in order)
            {
                var it = byGuid[g];
                if (it.HasAsset && !it.ContentComplete && it.Size <= FullCap && NeedsFullContent(it)) need[g + "#0"] = it;
            }
            foreach (var kv in copies)
                if (!kv.Value.ContentComplete && kv.Value.Size <= FullCap && NeedsFullContent(kv.Value)) need[kv.Key] = kv.Value;
            if ((need.Count > 0 || links.Count > 0) && reopen != null)
            {
                var count = new Dictionary<string, int>();
                long budget = LinkBudget;
                using (var s2 = reopen())
                {
                    TarReader.Read(s2, (e, data) =>
                    {
                        if (!e.IsFile) return;
                        byte[] body = null;
                        string guid, part;
                        if (Split(e.Name, out guid, out part, null) && part == "asset")
                        {
                            int n;
                            count.TryGetValue(guid, out n);
                            count[guid] = n + 1;
                            PackageItem it;
                            if (need.TryGetValue(guid + "#" + n, out it))
                            {
                                body = data.ReadUpTo(FullCap);
                                it.Content = body;
                                it.ContentComplete = body.LongLength == e.Size;
                            }
                        }
                        bool esc;
                        List<Link> ls;
                        if (links.Count == 0 || !links.TryGetValue(WindowsPath(e.Name, out esc), out ls) || esc) return;
                        if (body == null)
                        {
                            if (budget <= 0) return;
                            body = data.ReadUpTo(Math.Min(FullCap, budget));
                            budget -= body.LongLength;
                        }
                        foreach (var l in ls)
                        {
                            if (l.Part == "asset")
                            {
                                if (l.Filled) continue;   // 같은 이름의 대상이 또 있으면 첫 번째 것
                                l.Item.Content = body;
                                l.Item.Size = e.Size;
                                l.Item.ContentComplete = body.LongLength == e.Size;
                                l.Filled = true;
                            }
                            else if (string.IsNullOrEmpty(l.Item.Path))
                            {
                                var text = Encoding.UTF8.GetString(body, 0, (int)Math.Min(body.LongLength, 64 * 1024));
                                int nl = text.IndexOfAny(new[] { '\n', '\r' });
                                l.Item.Path = (nl < 0 ? text : text.Substring(0, nl)).Trim();
                            }
                        }
                    });
                }
                // 경로를 링크로 적은 항목: 따로 검사하는 사본들도 그 경로를 쓴다
                foreach (var kv in copies)
                    if (string.IsNullOrEmpty(kv.Value.Path)) kv.Value.Path = byGuid[kv.Value.Guid].Path ?? "";
            }

            totalBytes = total;
            return items;
        }

        /// <summary>
        /// One item from files already on disk (what Unity's own import window has unpacked), read with the same
        /// limits as a package: the first 1 MB of any file, all of a script, DLL or nested package up to 256 MB.
        /// </summary>
        public static PackageItem FromFiles(string guid, string path, string assetFile, string metaFile)
        {
            var it = new PackageItem { Guid = guid ?? "", Path = path ?? "" };
            if (!string.IsNullOrEmpty(metaFile) && File.Exists(metaFile))
            {
                it.HasMeta = true;
                it.Meta = Encoding.UTF8.GetString(ReadUpTo(metaFile, 256 * 1024));
            }
            if (!string.IsNullOrEmpty(assetFile) && File.Exists(assetFile))
            {
                it.HasAsset = true;
                it.Size = new FileInfo(assetFile).Length;
                it.Content = ReadUpTo(assetFile, FirstPassCap);
                if (it.Content.LongLength < it.Size && it.Size <= FullCap && NeedsFullContent(it))
                    it.Content = ReadUpTo(assetFile, FullCap);
                it.ContentComplete = it.Content.LongLength == it.Size;
            }
            return it;
        }

        static byte[] ReadUpTo(string file, long max)
        {
            using (var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var buf = new byte[(int)Math.Min(max, s.Length)];
                int got = 0, n;
                while (got < buf.Length && (n = s.Read(buf, got, buf.Length - got)) > 0) got += n;
                if (got == buf.Length) return buf;
                var cut = new byte[got];
                Buffer.BlockCopy(buf, 0, cut, 0, got);
                return cut;
            }
        }

        static bool NeedsFullContent(PackageItem it)
        {
            switch (it.Extension)
            {
                case ".cs": case ".js": case ".boo": case ".dll": case ".winmd":
                case ".unitypackage": case ".rsp": case ".asmdef": case ".asmref":
                    return true;
            }
            // 확장자는 다르지만 실행 파일 헤더가 보이는 경우
            return it.Content != null && it.Content.Length >= 2 && it.Content[0] == 'M' && it.Content[1] == 'Z';
        }

        public static string NormalizeEntryName(string name)
        {
            name = name.Replace('\\', '/');
            while (name.StartsWith("./")) name = name.Substring(2);
            return name.TrimStart('/');
        }

        /// <summary>
        /// 이름을 Windows가 실제로 만드는 경로로 맞춘다: 빈 칸·'.' 조각을 빼고, 조각 끝의 점·공백을 지운다(Windows는 'asset.'을 'asset'으로 만든다).
        /// 대소문자는 바꾸지 않는다. '..'이 있으면 escapes.
        /// </summary>
        public static string WindowsPath(string name, out bool escapes)
        {
            escapes = false;
            var parts = new List<string>();
            foreach (var raw in name.Replace('\\', '/').Split('/'))
            {
                if (raw.Length == 0 || raw == ".") continue;
                if (raw == "..") { escapes = true; parts.Add(raw); continue; }
                var p = raw.TrimEnd('.', ' ');
                parts.Add(p.Length == 0 ? raw : p);
            }
            return string.Join("/", parts.ToArray());
        }

        /// <summary>GUID와 항목 이름(소문자). 이름이 Unity가 만드는 형태와 다르면 note에 적는다.</summary>
        internal static bool Split(string name, out string guid, out string part, Action<string> note)
        {
            guid = part = null;
            bool escapes;
            var canon = WindowsPath(name, out escapes);
            if (escapes) { if (note != null) note(Loc.T("폴더 밖으로 나가는 항목 이름: ") + name); return false; }
            int slash = canon.IndexOf('/');
            if (slash <= 0)
            {
                if (note != null && canon.Length > 0) note(Loc.T("알 수 없는 항목: ") + name);
                return false;
            }
            guid = canon.Substring(0, slash).ToLowerInvariant();
            part = canon.Substring(slash + 1).ToLowerInvariant();
            if (note != null)
            {
                if (Array.IndexOf(KnownParts, part) < 0) note(Loc.T("알 수 없는 항목: ") + name);
                else if (NormalizeEntryName(name) != canon.Substring(0, slash) + "/" + canon.Substring(slash + 1) || canon.Substring(slash + 1) != part)
                    note(Loc.T("이름을 바꿔 적은 항목: ") + name);
            }
            return true;
        }
    }
}
