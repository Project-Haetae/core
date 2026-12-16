using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace Haetae
{
    public sealed class VccRepo
    {
        public string Guid, Name, Url, ListingFile;
        public bool Official;
        public int Packages, Versions, NoSha;
        /// <summary>Each package's newest version, as the listing gives it (for "받아서 검사").</summary>
        public readonly List<VccPackage> Latest = new List<VccPackage>();
    }

    public sealed class VccSummary
    {
        public string Folder;
        public readonly List<VccRepo> Repos = new List<VccRepo>();
        public int Packages, Versions, NoSha;
        /// <summary>When the state was last remembered; null on the first check.</summary>
        public DateTime? SeenAt;
        internal readonly List<string> Rows = new List<string>();

        public VccRepo Find(string guid)
        {
            foreach (var r in Repos) if (r.Guid == guid) return r;
            return null;
        }
    }

    /// <summary>
    /// Checks the VPM repositories added to VCC, from the listing files they already downloaded.
    /// Reads only; never connects to the internet. The only file it writes is its own record (Remember).
    /// </summary>
    public static class VccAudit
    {
        const long MaxListing = 64L << 20;
        const string SeenHeader = "#haetae-vcc";

        public static string DefaultFolder()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VRChatCreatorCompanion");
        }

        public static string DefaultSeenFile()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Haetae", "vcc-seen.tsv");
        }

        public static bool Available(string folder)
        {
            return !string.IsNullOrEmpty(folder) && File.Exists(Path.Combine(folder, "settings.json"));
        }

        sealed class Ver { public string Version, Sha, Zip; public Dictionary<string, object> Manifest; }
        sealed class Pkg { public string Name; public readonly List<Ver> Versions = new List<Ver>(); public Ver Latest; }
        sealed class Repo
        {
            public VccRepo Info; public PackageItem Item; public string Key; public bool Dup; public string Home;
            public readonly Dictionary<string, Pkg> Pkgs = new Dictionary<string, Pkg>(StringComparer.Ordinal);
            public readonly Dictionary<string, List<string>> Lines = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            public void Add(string rule, string line)
            {
                List<string> l;
                if (!Lines.TryGetValue(rule, out l)) Lines[rule] = l = new List<string>();
                if (!l.Contains(line)) l.Add(line);
            }
        }

        public static ScanReport Run(string folder, string seenFile)
        {
            var sw = Stopwatch.StartNew();
            var report = new ScanReport { PackagePath = folder, PackageName = Loc.T("VCC 저장소"), Vcc = new VccSummary { Folder = folder } };
            try { Audit(folder, seenFile, report); }
            catch (Exception e)
            {
                report.Error = e.Message;
                report.PackageFindings.Add(F("vcc.error", Severity.Medium, Category.Other, Loc.T("저장소 목록을 읽지 못함"), e.Message));
            }
            report.Seconds = sw.Elapsed.TotalSeconds;
            return report;
        }

        static void Audit(string folder, string seenFile, ScanReport report)
        {
            var settingsPath = Path.Combine(folder, "settings.json");
            if (!File.Exists(settingsPath)) throw new FileNotFoundException(Loc.T("VCC 설정 파일(settings.json)을 찾지 못했습니다. VCC를 한 번 실행한 뒤 다시 점검하세요."));
            var settings = Json.Parse(ReadText(settingsPath)) as Dictionary<string, object>;
            if (settings == null) throw new FormatException(Loc.T("VCC 설정 파일의 형식이 예상과 다릅니다."));
            var reposDir = Path.GetFullPath(Path.Combine(folder, "Repos"));

            // Built-in VRChat listings first, then the ones the user added.
            var repos = new List<Repo>();
            foreach (var builtin in new[] { "vrc-official.json", "vrc-curated.json" })
            {
                var p = Path.Combine(reposDir, builtin);
                if (File.Exists(p)) repos.Add(Load(p, null, null, true, repos.Count));
            }
            var user = Arr(settings, "userRepos");
            if (user != null)
                foreach (var o in user)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    var local = Str(d, "localPath");
                    string path = null;
                    if (!string.IsNullOrEmpty(local))
                    {
                        try
                        {
                            var full = Path.GetFullPath(local);
                            // Only listing files inside VCC's own Repos folder.
                            if (full.StartsWith(reposDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && full.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) path = full;
                        }
                        catch (Exception) { }
                    }
                    repos.Add(Load(path, Str(d, "name"), Str(d, "url"), false, repos.Count));
                }

            // Same repository added twice (the address differs only in case).
            var keys = new Dictionary<string, Repo>(StringComparer.Ordinal);
            foreach (var r in repos)
            {
                Repo first;
                if (r.Key.Length > 0 && keys.TryGetValue(r.Key, out first))
                {
                    r.Dup = true;
                    r.Item.Findings.Add(F("vcc.duprepo", Severity.Low, Category.Other, Loc.T("같은 저장소가 두 번 추가됨"),
                        Loc.T("주소가 같은(대소문자만 다른) 저장소가 이미 있습니다: ") + first.Info.Name + Loc.T("\n하나는 VCC 설정에서 지워도 됩니다.")));
                }
                else if (r.Key.Length > 0) keys[r.Key] = r;
            }

            foreach (var r in repos) if (!r.Dup) CheckRepo(r);
            Overlaps(repos);
            Compare(repos, seenFile, report);

            var vcc = report.Vcc;
            foreach (var r in repos)
            {
                foreach (var kv in r.Lines) r.Item.Findings.Add(Make(kv.Key, kv.Value, r.Info));
                // by rating; within one rating the long background lists go last (stable order otherwise)
                var ordered = new List<Finding>(r.Item.Findings);
                ordered.Sort((a, b) => a.Severity != b.Severity ? b.Severity.CompareTo(a.Severity)
                    : Background(a) != Background(b) ? Background(a).CompareTo(Background(b)) : r.Item.Findings.IndexOf(a).CompareTo(r.Item.Findings.IndexOf(b)));
                r.Item.Findings.Clear(); r.Item.Findings.AddRange(ordered);
                report.Items.Add(r.Item);
                report.TotalBytes += r.Item.Size;
                vcc.Repos.Add(r.Info);
                if (r.Dup) continue;
                vcc.Packages += r.Info.Packages; vcc.Versions += r.Info.Versions; vcc.NoSha += r.Info.NoSha;
                foreach (var p in r.Pkgs.Values)
                    foreach (var v in p.Versions)
                        vcc.Rows.Add(Clean(r.Key) + "\t" + Clean(p.Name) + "\t" + Clean(v.Version) + "\t" + Clean(v.Sha) + "\t" + Clean(v.Zip));
            }
        }

        static Repo Load(string path, string name, string url, bool builtin, int index)
        {
            var r = new Repo();
            var info = new VccRepo { Guid = "vcc:" + index, ListingFile = path };
            r.Info = info;
            Dictionary<string, object> repo = null;
            string error = null;
            long size = 0;
            if (path == null || !File.Exists(path)) error = Loc.T("VCC가 받아 둔 목록 파일이 없습니다. VCC에서 저장소를 새로 고친 뒤 다시 점검하세요.");
            else
            {
                try
                {
                    size = new FileInfo(path).Length;
                    if (size > MaxListing) throw new InvalidDataException(Loc.T("목록 파일이 너무 큽니다."));
                    var root = Json.Parse(ReadText(path)) as Dictionary<string, object>;
                    // VCC keeps { headers, repo: {...} }; a raw listing is the repo object itself.
                    repo = root == null ? null : (Obj(root, "repo") ?? root);
                    if (repo == null) throw new FormatException(Loc.T("목록 파일의 형식이 예상과 다릅니다."));
                }
                catch (Exception e) { error = e.Message; repo = null; }
            }

            info.Url = Show(url ?? (repo != null ? Str(repo, "url") : null) ?? "");
            info.Name = Show(name ?? (repo != null ? Str(repo, "name") : null) ?? info.Url);
            if (info.Name.Length == 0) info.Name = Loc.T("(이름 없는 저장소)");
            info.Official = builtin && Host(info.Url) == "packages.vrchat.com";
            r.Key = (url ?? (repo != null ? Str(repo, "url") : null) ?? "").Trim().ToLowerInvariant();
            r.Item = new PackageItem { Guid = info.Guid, Path = info.Name.Replace('/', '／'), Size = size, Kind = ItemKind.Asset };

            if (error != null)
            {
                r.Item.Findings.Add(F("vcc.unreadable", Severity.Medium, Category.Other, Loc.T("저장소 목록을 읽지 못함"), error));
                return r;
            }

            var pkgs = Obj(repo, "packages");
            if (pkgs != null)
                foreach (var kv in pkgs)
                {
                    var p = new Pkg { Name = kv.Key };
                    var vers = Obj(kv.Value as Dictionary<string, object>, "versions");
                    if (vers == null) continue;
                    foreach (var vk in vers)
                    {
                        var m = vk.Value as Dictionary<string, object>;
                        if (m == null) continue;
                        var v = new Ver { Version = vk.Key, Sha = (Str(m, "zipSHA256") ?? "").Trim().ToLowerInvariant(), Zip = (Str(m, "url") ?? "").Trim(), Manifest = m };
                        p.Versions.Add(v);
                        if (p.Latest == null || CompareVersions(v.Version, p.Latest.Version) > 0) p.Latest = v;
                        info.Versions++;
                        if (v.Sha.Length == 0) info.NoSha++;
                    }
                    if (p.Versions.Count == 0) continue;
                    r.Pkgs[p.Name] = p;
                }
            info.Packages = r.Pkgs.Count;
            foreach (var p in r.Pkgs.Values)
                info.Latest.Add(new VccPackage { Repo = info.Name, Name = p.Name, Version = p.Latest.Version, Sha = p.Latest.Sha, Zip = p.Latest.Zip });
            info.Latest.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            r.Home = HomeNamespace(r, repo != null ? Str(repo, "id") : null);
            return r;
        }

        static void CheckRepo(Repo r)
        {
            if (r.Key.StartsWith("http://", StringComparison.Ordinal)) r.Add("vcc.http", "· " + r.Info.Url);
            var noSha = new List<string>();
            foreach (var p in r.Pkgs.Values)
            {
                var name = Show(p.Name);
                var missing = new List<string>();
                foreach (var v in p.Versions)
                {
                    if (v.Zip.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) r.Add("vcc.http", "· " + name + " " + Show(v.Version) + ": " + Show(v.Zip));
                    if (v.Sha.Length == 0) missing.Add(v.Version);
                }
                if (missing.Count > 0)
                {
                    missing.Sort(CompareVersions);
                    noSha.Add("· " + name + ": " + missing.Count + Loc.T("개") + "  (" + Show(missing[0]) + (missing.Count > 1 ? " … " + Show(missing[missing.Count - 1]) : "") + ")");
                }

                if (!VpmManifest.NameRx.IsMatch(p.Name)) r.Add("vcc.badname", "· " + name);
                else if (VpmManifest.IsOfficialName(p.Name) && !VpmManifest.ListingOwnsName(r.Key, r.Info.Official, p.Name)) r.Add("vcc.officialname", "· " + name + " " + Show(p.Latest.Version));
                var m = p.Latest.Manifest;
                var inner = Str(m, "name");
                if (inner != null && inner != p.Name) r.Add("vcc.namemismatch", "· " + name + "  ≠  " + Show(inner));

                foreach (var key in new[] { "legacyFolders", "legacyFiles" })
                {
                    var d = Obj(m, key);
                    if (d == null) continue;
                    foreach (var kv in d)
                    {
                        var path = kv.Key.Replace('\\', '/').Trim();
                        if (!VpmManifest.LegacyDanger(path)) continue;
                        if (r.Info.Official && VrchatOwnFolder(path)) r.Add("vcc.legacy.own", "· " + name + " " + Show(p.Latest.Version) + ": " + Show(path));
                        else r.Add("vcc.legacy", "· " + name + " " + Show(p.Latest.Version) + ": " + Show(path));
                    }
                }
                foreach (var key in new[] { "vpmDependencies", "dependencies" })
                {
                    var d = Obj(m, key);
                    if (d == null) continue;
                    foreach (var kv in d)
                    {
                        var val = kv.Value as string ?? "";
                        if (!VpmManifest.VersionRx.IsMatch(val)) r.Add("vcc.urldep", "· " + name + " → " + Show(kv.Key) + ": " + Show(val));
                    }
                }
                r.Add("vcc.packages", "· " + name + "  " + Show(p.Latest.Version));
            }
            foreach (var l in noSha) r.Add("vcc.nosha", l);
        }

        /// <summary>Folders the VRChat SDK itself used before VPM (only accepted from VRChat's own listings).</summary>
        static bool VrchatOwnFolder(string p)
        {
            var t = p.TrimEnd('/');
            foreach (var own in new[] { "Assets/VRCSDK", "Assets/Udon", "Assets/UdonSharp" })
                if (t.Equals(own, StringComparison.OrdinalIgnoreCase) || t.StartsWith(own + "/", StringComparison.OrdinalIgnoreCase)) return true;
            return t.StartsWith("Packages/com.vrchat.", StringComparison.OrdinalIgnoreCase) && t.IndexOf('/', "Packages/".Length) < 0 && t.IndexOf("..", StringComparison.Ordinal) < 0;
        }

        /// <summary>The namespace most of a repository's packages use (moe.soumt, dev.rerac ...).</summary>
        static string HomeNamespace(Repo r, string id)
        {
            if (!string.IsNullOrEmpty(id))
            {
                var idNs = Namespace(id);
                foreach (var n in r.Pkgs.Keys) if (Namespace(n) == idNs) return idNs;
            }
            var count = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var n in r.Pkgs.Keys) { var ns = Namespace(n); int c; count.TryGetValue(ns, out c); count[ns] = c + 1; }
            string best = null; int bestN = 0;
            foreach (var kv in count)
                if (kv.Value > bestN || (kv.Value == bestN && string.CompareOrdinal(kv.Key, best) < 0)) { best = kv.Key; bestN = kv.Value; }
            return best;
        }

        static string Namespace(string name)
        {
            var parts = name.Split('.');
            return parts.Length >= 2 ? parts[0] + "." + parts[1] : name;
        }

        static bool IsHome(Repo r, string pkg) { return r.Info.Official || Namespace(pkg) == r.Home; }

        static string MaxVersion(Repo r, string pkg) { return r.Pkgs[pkg].Latest.Version; }

        /// <summary>Several repositories serving the same package name: the highest version wins in VCC.</summary>
        static void Overlaps(List<Repo> repos)
        {
            var byName = new Dictionary<string, List<Repo>>(StringComparer.Ordinal);
            foreach (var r in repos)
            {
                if (r.Dup) continue;
                foreach (var n in r.Pkgs.Keys)
                {
                    List<Repo> l;
                    if (!byName.TryGetValue(n, out l)) byName[n] = l = new List<Repo>();
                    l.Add(r);
                }
            }

            foreach (var kv in byName)
            {
                var name = kv.Key; var list = kv.Value;
                if (list.Count < 2) continue;
                var shown = Show(name);

                // Same version, different file.
                for (int i = 0; i < list.Count; i++)
                    for (int j = i + 1; j < list.Count; j++)
                        foreach (var a in list[i].Pkgs[name].Versions)
                            foreach (var b in list[j].Pkgs[name].Versions)
                                if (a.Version == b.Version && a.Sha.Length > 0 && b.Sha.Length > 0 && a.Sha != b.Sha)
                                {
                                    list[i].Add("vcc.conflict", "· " + shown + " " + Show(a.Version) + "  ↔  " + list[j].Info.Name);
                                    list[j].Add("vcc.conflict", "· " + shown + " " + Show(a.Version) + "  ↔  " + list[i].Info.Name);
                                }

                var homes = new List<Repo>(); var foreigns = new List<Repo>();
                foreach (var r in list) (IsHome(r, name) ? homes : foreigns).Add(r);

                foreach (var f in foreigns)
                {
                    if (homes.Count == 0) { f.Add("vcc.shared", "· " + shown + "  (" + Others(list, f) + ")"); continue; }
                    Repo top = homes[0];
                    foreach (var h in homes) if (CompareVersions(MaxVersion(h, name), MaxVersion(top, name)) > 0) top = h;
                    var fMax = MaxVersion(f, name); var hMax = MaxVersion(top, name);
                    if (CompareVersions(fMax, hMax) > 0)
                        f.Add("vcc.shadow", "· " + shown + " " + Show(fMax) + Loc.T("  (원래 저장소 ") + top.Info.Name + " " + Show(hMax) + ")");
                    else if (Mirrors(f, homes, name, true))
                        f.Add("vcc.mirror", "· " + shown + "  (" + top.Info.Name + ")");
                    else if (Mirrors(f, homes, name, false))
                        f.Add("vcc.mirror.unverified", "· " + shown + "  (" + top.Info.Name + ")");
                    else
                        f.Add("vcc.foreign", "· " + shown + " " + Show(fMax) + Loc.T("  (원래 저장소 ") + top.Info.Name + " " + Show(hMax) + ")");
                }

                // Two community repositories that both look like the owner.
                var community = homes.FindAll(h => !h.Info.Official);
                if (community.Count >= 2)
                    foreach (var h in community)
                        h.Add("vcc.shared", "· " + shown + " " + Show(MaxVersion(h, name)) + "  (" + Others(community, h) + ")");
            }
        }

        static string Others(List<Repo> list, Repo me)
        {
            var names = new List<string>();
            foreach (var r in list) if (r != me) names.Add(r.Info.Name);
            return string.Join(", ", names.ToArray());
        }

        /// <summary>Every version the repository serves is also in an owner repository, with the same file.</summary>
        static bool Mirrors(Repo f, List<Repo> homes, string name, bool sameFile)
        {
            foreach (var v in f.Pkgs[name].Versions)
            {
                bool same = false;
                foreach (var h in homes)
                    foreach (var hv in h.Pkgs[name].Versions)
                        if (hv.Version == v.Version && (!sameFile || (v.Sha.Length > 0 && hv.Sha.Length > 0 ? v.Sha == hv.Sha : v.Zip == hv.Zip))) same = true;
                if (!same) return false;
            }
            return true;
        }

        // ───────────── what changed since the remembered state ─────────────

        static void Compare(List<Repo> repos, string seenFile, ScanReport report)
        {
            var seen = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var seenRepos = new HashSet<string>(StringComparer.Ordinal);
            var seenPkgs = new HashSet<string>(StringComparer.Ordinal);
            var seenNames = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal); // package -> repositories serving it
            DateTime? at = null;
            if (!string.IsNullOrEmpty(seenFile) && File.Exists(seenFile) && new FileInfo(seenFile).Length <= MaxListing)
            {
                foreach (var line in File.ReadAllLines(seenFile, Encoding.UTF8))
                {
                    var c = line.Split('\t');
                    if (c.Length >= 3 && c[0] == SeenHeader)
                    {
                        long t;
                        if (long.TryParse(c[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out t)) at = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(t).ToLocalTime();
                        continue;
                    }
                    if (c.Length != 5 || at == null) continue;
                    seen[c[0] + "\t" + c[1] + "\t" + c[2]] = c;
                    seenRepos.Add(c[0]);
                    seenPkgs.Add(c[0] + "\t" + c[1]);
                    HashSet<string> rs;
                    if (!seenNames.TryGetValue(c[1], out rs)) seenNames[c[1]] = rs = new HashSet<string>(StringComparer.Ordinal);
                    rs.Add(c[0]);
                }
            }
            report.Vcc.SeenAt = at;
            if (at == null)
            {
                report.PackageFindings.Add(F("vcc.seen", Severity.Info, Category.Other, Loc.T("처음 점검이라 비교할 기록이 없음"),
                    Loc.T("'지금 목록을 기준으로 삼기'를 누르면, 다음 점검부터 그사이 새로 올라오거나 바뀐 버전을 알려 드립니다.")));
                return;
            }
            report.PackageFindings.Add(F("vcc.seen", Severity.Info, Category.Other, Loc.T("기준 목록과 비교함"),
                Loc.T("기준으로 삼은 때: ") + at.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));

            foreach (var r in repos)
            {
                if (r.Dup || r.Pkgs.Count == 0) continue;
                var key = Clean(r.Key);
                if (!seenRepos.Contains(key))
                {
                    r.Add("vcc.newrepo", "· " + r.Info.Url);
                    foreach (var p in r.Pkgs.Values)
                    {
                        HashSet<string> before;
                        if (!seenNames.TryGetValue(Clean(p.Name), out before)) continue;
                        var others = new List<string>();
                        foreach (var o in repos) if (!o.Dup && o != r && before.Contains(Clean(o.Key))) others.Add(o.Info.Name);
                        var olds = repos.FindAll(o => !o.Dup && o != r && before.Contains(Clean(o.Key)) && o.Pkgs.ContainsKey(p.Name));
                        if (olds.Count > 0 && Mirrors(r, olds, p.Name, true)) continue;
                        if (others.Count > 0) r.Add("vcc.takeover", "· " + Show(p.Name) + " " + Show(p.Latest.Version) + Loc.T("  (전에는 ") + string.Join(", ", others.ToArray()) + Loc.T("에서만 올림)"));
                    }
                    continue;
                }
                foreach (var p in r.Pkgs.Values)
                {
                    bool knownPkg = seenPkgs.Contains(key + "\t" + Clean(p.Name));
                    HashSet<string> before;
                    if (!knownPkg && seenNames.TryGetValue(Clean(p.Name), out before) && before.Count > 0)
                    {
                        var others = new List<string>();
                        foreach (var o in repos) if (!o.Dup && before.Contains(Clean(o.Key))) others.Add(o.Info.Name);
                        var olds = repos.FindAll(o => !o.Dup && o != r && before.Contains(Clean(o.Key)) && o.Pkgs.ContainsKey(p.Name));
                        if (olds.Count > 0 && Mirrors(r, olds, p.Name, true)) continue; // the same files the other repository serves
                        r.Add("vcc.takeover", "· " + Show(p.Name) + " " + Show(p.Latest.Version) + Loc.T("  (전에는 ") + (others.Count > 0 ? string.Join(", ", others.ToArray()) : Loc.T("다른 저장소")) + Loc.T("에서만 올림)"));
                        continue;
                    }
                    foreach (var v in p.Versions)
                    {
                        string[] old;
                        var line = "· " + Show(p.Name) + " " + Show(v.Version);
                        if (seen.TryGetValue(key + "\t" + Clean(p.Name) + "\t" + Clean(v.Version), out old))
                        {
                            bool shaChanged = old[3].Length > 0 && Clean(v.Sha).Length > 0 && old[3] != Clean(v.Sha);
                            bool shaRemoved = old[3].Length > 0 && Clean(v.Sha).Length == 0;
                            bool zipChanged = old[4] != Clean(v.Zip);
                            if (shaChanged || shaRemoved || zipChanged) r.Add("vcc.changed", line);
                        }
                        else if (!knownPkg) r.Add("vcc.newpkg", line);
                        else r.Add("vcc.newver", line);
                    }
                }
            }
        }

        /// <summary>Saves the current state as the one later checks compare with.</summary>
        public static void Remember(ScanReport report, string seenFile)
        {
            if (report == null || report.Vcc == null) return;
            var dir = Path.GetDirectoryName(seenFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var sb = new StringBuilder();
            long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            sb.Append(SeenHeader).Append("\t1\t").Append(now.ToString(CultureInfo.InvariantCulture)).Append('\n');
            foreach (var row in report.Vcc.Rows) sb.Append(row).Append('\n');
            var tmp = seenFile + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            if (File.Exists(seenFile)) File.Delete(seenFile);
            File.Move(tmp, seenFile);
        }

        // ───────────── findings ─────────────

        static int Background(Finding f) { return f.RuleId == "vcc.nosha" || f.RuleId == "vcc.packages" ? 1 : 0; }

        static Finding Make(string rule, List<string> lines, VccRepo repo)
        {
            var list = Join(lines);
            switch (rule)
            {
                case "vcc.http":
                    return F(rule, Severity.High, Category.Network, Loc.T("암호화 없이(http) 받는 주소"),
                        Loc.T("https가 아닌 주소라서, 같은 네트워크(공용 와이파이 등)에 있는 누군가가 중간에서 목록이나 패키지를 바꿔치기할 수 있습니다.\n") + list);
                case "vcc.officialname":
                    return F(rule, Severity.High, Category.Overwrite, Loc.T("공식 패키지 이름으로 올림"),
                        Loc.T("그 이름의 공식 저장소가 아닌데 VRChat·Unity 공식 패키지나 이 검사 도구의 이름을 씁니다. 이 저장소가 더 높은 버전을 올리면 VCC가 공식 패키지 대신 이것을 설치할 수 있습니다.\n") + list);
                case "vcc.badname":
                    return F(rule, Severity.High, Category.Overwrite, Loc.T("설치 폴더 이름이 이상한 패키지"),
                        Loc.T("패키지 이름이 그대로 설치 폴더(Packages/이름)가 됩니다. 정상적인 형식(com.회사.이름)이 아니라서 다른 곳에 파일을 쓰려는 것일 수 있습니다.\n") + list);
                case "vcc.legacy":
                    return F(rule, Severity.High, Category.FileSystem, Loc.T("설치할 때 중요한 폴더를 지우는 패키지"),
                        Loc.T("최신 버전의 legacyFolders·legacyFiles가 Assets 전체, SDK, 프로젝트 설정처럼 중요한 곳을 가리킵니다. 설치하면 VCC가 그곳을 지웁니다.\n") + list);
                case "vcc.conflict":
                    return F(rule, Severity.High, Category.Overwrite, Loc.T("같은 버전인데 다른 파일을 올림"),
                        Loc.T("다른 저장소와 같은 패키지·같은 버전인데 zip 해시가 다릅니다. VCC는 둘 중 하나를 골라 설치하므로, 어느 쪽이 설치될지 알 수 없습니다.\n") + list);
                case "vcc.shadow":
                    return F(rule, Severity.High, Category.Overwrite, Loc.T("원래 저장소보다 높은 버전을 올림"),
                        Loc.T("다른 작성자의 패키지를 원래 저장소보다 높은 버전으로 올립니다. VCC는 가장 높은 버전을 고르므로, 업데이트하면 원래 패키지 대신 이 저장소의 파일이 설치됩니다.\n") + list);
                case "vcc.changed":
                    return F(rule, Severity.High, Category.Overwrite, Loc.T("이미 있던 버전의 파일이 바뀜"),
                        Loc.T("기준 목록과 같은 패키지·같은 버전인데 zip 주소나 해시가 바뀌었습니다. 정상적인 배포에서는 거의 일어나지 않는 일로, 저장소가 탈취되었을 수 있습니다. 업데이트하기 전에 작성자에게 확인하세요.\n") + list);
                case "vcc.takeover":
                    return F(rule, Severity.High, Category.Overwrite, Loc.T("다른 저장소가 올리던 패키지를 새로 올리기 시작함"),
                        Loc.T("기준 목록에서는 다른 저장소만 올리던 패키지 이름을, 이 저장소가 새로 올리기 시작했습니다. 저장소를 탈취해 패키지를 바꿔치기할 때 흔히 보이는 모습입니다. 작성자가 저장소를 옮긴 것인지 꼭 확인하세요.\n") + list);
                case "vcc.legacy.own":
                    return F(rule, Severity.Info, Category.FileSystem, Loc.T("VRChat이 예전 SDK 폴더를 지움"),
                        Loc.T("VRChat 공식 목록의 SDK가 설치할 때 예전 방식(.unitypackage)으로 넣은 SDK 폴더를 지웁니다. VRChat이 직접 올린 목록이라 정상입니다.\n") + list);
                case "vcc.mirror.unverified":
                    return F(rule, Severity.Low, Category.Other, Loc.T("다른 저장소의 패키지를 올림 (같은 파일인지 확인할 수 없음)"),
                        Loc.T("원래 저장소에도 있는 버전만 올리지만, 해시가 없거나 받는 주소가 달라서 같은 파일인지 확인할 수 없습니다. 원래 저장소보다 낮거나 같은 버전이라 지금은 이 저장소의 파일이 설치되지 않습니다.\n") + list);
                case "vcc.foreign":
                    return F(rule, Severity.Medium, Category.Overwrite, Loc.T("다른 저장소의 패키지를 다른 파일로 올림"),
                        Loc.T("다른 작성자의 패키지를 올리는데, 원래 저장소에 없는 버전이거나 파일이 다릅니다. 지금은 원래 저장소보다 낮은 버전이라 설치되지 않지만, 이 저장소가 더 높은 버전을 올리면 그때는 이 저장소의 파일이 설치됩니다.\n") + list);
                case "vcc.shared":
                    return F(rule, Severity.Medium, Category.Overwrite, Loc.T("여러 저장소가 같은 패키지를 올림"),
                        Loc.T("같은 이름의 패키지를 다른 저장소도 올립니다. VCC는 그중 가장 높은 버전을 설치하므로, 어느 저장소에서 오는지 확인하세요.\n") + list);
                case "vcc.newpkg":
                    return F(rule, Severity.Medium, Category.Other, Loc.T("새로 올리기 시작한 패키지"),
                        Loc.T("지난번 점검 뒤에 이 저장소가 새로 올린 패키지입니다. 다른 작성자의 패키지 이름이라면 특히 확인하세요.\n") + list);
                case "vcc.urldep":
                    return F(rule, Severity.Medium, Category.Network, Loc.T("버전 대신 주소가 적힌 의존성"),
                        Loc.T("최신 버전이 다른 패키지를 버전이 아니라 주소·경로로 가리킵니다. 이 검사 도구가 보지 못한 코드가 함께 설치될 수 있습니다.\n") + list);
                case "vcc.namemismatch":
                    return F(rule, Severity.Medium, Category.Overwrite, Loc.T("목록과 패키지의 이름이 다름"),
                        Loc.T("저장소 목록에 적힌 이름과 패키지 안의 이름이 다릅니다. 설치될 때 어느 이름이 쓰일지 확인하세요.\n") + list);
                case "vcc.nosha":
                    return F(rule, Severity.Low, Category.Other, Loc.T("해시(zipSHA256)가 없는 버전 ") + repo.NoSha + Loc.T("개"),
                        Loc.T("목록에 zip의 해시가 없으면, 같은 주소의 zip 내용이 나중에 바뀌어도 VCC가 알아채지 못합니다.\n") + list);
                case "vcc.mirror":
                    return F(rule, Severity.Info, Category.Other, Loc.T("다른 저장소의 패키지를 같은 파일로 올림"),
                        Loc.T("원래 저장소와 같은 버전·같은 파일만 올립니다. 지금은 문제없지만, 이 저장소가 더 높은 버전을 올리면 위험으로 바뀝니다.\n") + list);
                case "vcc.newver":
                    return F(rule, Severity.Info, Category.Other, Loc.T("새로 올라온 버전 ") + lines.Count + Loc.T("개"),
                        Loc.T("업데이트하기 전에 저장소 점검의 '받아서 검사'로 확인할 수 있습니다.\n") + list);
                case "vcc.newrepo":
                    return F(rule, Severity.Info, Category.Other, Loc.T("지난번 점검 뒤에 추가된 저장소"), list);
                case "vcc.packages":
                    return F(rule, Severity.Info, Category.Other, Loc.T("올리는 패키지 ") + lines.Count + Loc.T("개"), list);
                default:
                    return F(rule, Severity.Info, Category.Other, rule, list);
            }
        }

        // ───────────── helpers ─────────────

        /// <summary>Semantic-version order: 1.10.0 > 1.9.0, 1.0.0 > 1.0.0-beta.</summary>
        public static int CompareVersions(string a, string b)
        {
            a = StripBuild(a ?? ""); b = StripBuild(b ?? "");
            int da = a.IndexOf('-'), db = b.IndexOf('-');
            string ca = da < 0 ? a : a.Substring(0, da), cb = db < 0 ? b : b.Substring(0, db);
            int c = CompareParts(ca, cb);
            if (c != 0) return c;
            if (da < 0 && db < 0) return 0;
            if (da < 0) return 1;
            if (db < 0) return -1;
            return CompareParts(a.Substring(da + 1), b.Substring(db + 1));
        }

        static string StripBuild(string v) { int p = v.IndexOf('+'); return p < 0 ? v : v.Substring(0, p); }

        static int CompareParts(string a, string b)
        {
            var pa = a.Split('.'); var pb = b.Split('.');
            for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                if (i >= pa.Length) return -1;
                if (i >= pb.Length) return 1;
                long na, nb;
                bool ia = long.TryParse(pa[i], NumberStyles.None, CultureInfo.InvariantCulture, out na);
                bool ib = long.TryParse(pb[i], NumberStyles.None, CultureInfo.InvariantCulture, out nb);
                int c = ia && ib ? na.CompareTo(nb) : ia ? -1 : ib ? 1 : string.CompareOrdinal(pa[i], pb[i]);
                if (c != 0) return c;
            }
            return 0;
        }

        static string Host(string url)
        {
            Uri u;
            return Uri.TryCreate(url ?? "", UriKind.Absolute, out u) ? u.Host.ToLowerInvariant() : "";
        }

        static string ReadText(string path)
        {
            if (new FileInfo(path).Length > MaxListing) throw new InvalidDataException(Loc.T("목록 파일이 너무 큽니다."));
            return File.ReadAllText(path, Encoding.UTF8);
        }

        /// <summary>For the record file: no tabs, line breaks or control characters.</summary>
        static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(Math.Min(s.Length, 400));
            foreach (var ch in s)
            {
                if (sb.Length >= 400) break;
                if (ch >= ' ' && ch != '\u007f') sb.Append(ch);
            }
            return sb.ToString().Trim();
        }

        /// <summary>For display: like Clean, shorter, with no rich-text tags.</summary>
        internal static string Show(string s)
        {
            var c = Clean(s).Replace('<', '‹').Replace('>', '›');
            return c.Length > 120 ? c.Substring(0, 120) + "…" : c;
        }

        static string Join(List<string> l)
        {
            const int cap = 30;
            var shown = l.Count > cap ? l.GetRange(0, cap) : l;
            return string.Join("\n", shown.ToArray()) + (l.Count > cap ? Loc.T("\n· 외 ") + (l.Count - cap) + Loc.T("개") : "");
        }

        static Finding F(string id, Severity s, Category c, string title, string detail)
        {
            return new Finding { RuleId = id, Severity = s, Category = c, Title = title, Detail = detail };
        }
        static string Str(Dictionary<string, object> o, string k) { object v; return o != null && o.TryGetValue(k, out v) ? v as string : null; }
        static Dictionary<string, object> Obj(Dictionary<string, object> o, string k) { object v; return o != null && o.TryGetValue(k, out v) ? v as Dictionary<string, object> : null; }
        static List<object> Arr(Dictionary<string, object> o, string k) { object v; return o != null && o.TryGetValue(k, out v) ? v as List<object> : null; }
    }
}
