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

        public static List<PackageItem> Read(Stream stream, Func<Stream> reopen, out long totalBytes)
        {
            var byGuid = new Dictionary<string, PackageItem>();
            var order = new List<string>();
            long total = 0;

            Func<string, PackageItem> get = g =>
            {
                PackageItem it;
                if (!byGuid.TryGetValue(g, out it)) { it = new PackageItem { Guid = g }; byGuid[g] = it; order.Add(g); }
                return it;
            };

            TarReader.Read(stream, (e, data) =>
            {
                if (!e.IsFile) return;
                total += e.Size;
                string guid, part;
                if (!Split(e.Name, out guid, out part)) return;
                var item = get(guid);
                switch (part)
                {
                    case "pathname":
                        var text = Encoding.UTF8.GetString(data.ReadUpTo(64 * 1024));
                        int nl = text.IndexOfAny(new[] { '\n', '\r' });
                        item.Path = (nl < 0 ? text : text.Substring(0, nl)).Trim();
                        break;
                    case "asset":
                        item.HasAsset = true;
                        item.Size = e.Size;
                        item.Content = data.ReadUpTo(FirstPassCap);
                        item.ContentComplete = item.Content.LongLength == e.Size;
                        break;
                    case "asset.meta":
                        item.HasMeta = true;
                        item.Meta = Encoding.UTF8.GetString(data.ReadUpTo(256 * 1024));
                        break;
                }
            });

            var items = new List<PackageItem>();
            foreach (var g in order)
            {
                var it = byGuid[g];
                if (it.Path == null) it.Path = "";
                items.Add(it);
            }

            // 2차: 전체 내용이 필요한데 1차에서 잘린 항목만 다시 읽는다.
            var need = new Dictionary<string, PackageItem>();
            foreach (var it in items)
                if (it.HasAsset && !it.ContentComplete && it.Size <= FullCap && NeedsFullContent(it))
                    need[it.Guid] = it;
            if (need.Count > 0 && reopen != null)
            {
                using (var s2 = reopen())
                {
                    TarReader.Read(s2, (e, data) =>
                    {
                        string guid, part;
                        if (!e.IsFile || !Split(e.Name, out guid, out part) || part != "asset") return;
                        PackageItem it;
                        if (!need.TryGetValue(guid, out it)) return;
                        it.Content = data.ReadUpTo(FullCap);
                        it.ContentComplete = it.Content.LongLength == e.Size;
                    });
                }
            }

            totalBytes = total;
            return items;
        }

        static bool NeedsFullContent(PackageItem it)
        {
            switch (it.Extension)
            {
                case ".cs": case ".js": case ".boo": case ".dll": case ".winmd":
                case ".unitypackage": case ".rsp": case ".asmdef":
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

        static bool Split(string name, out string guid, out string part)
        {
            name = NormalizeEntryName(name);
            int slash = name.IndexOf('/');
            if (slash <= 0) { guid = part = null; return false; }
            guid = name.Substring(0, slash);
            part = name.Substring(slash + 1);
            return true;
        }
    }
}
