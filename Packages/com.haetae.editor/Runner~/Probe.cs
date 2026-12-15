// Haetae sandbox runner — inside the sandbox, receives calls redirected from the package code by IL rewriting and records them.
// This file is compiled at runtime by Unity's bundled C# compiler and runs on Unity's bundled .NET 6. (It never ships as a binary.)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace Haetae.Runner
{
    public static class Probe
    {
        public const int Emulate = 0, Pass = 1, Quiet = 2;

        internal static TextWriter Out = Console.Out;
        internal static string Nonce = "";
        internal static volatile string CurrentEntry = "";
        internal static Func<byte[], Assembly> PayloadLoader;
        internal static HashSet<string> PackageAssemblies = new HashSet<string>();
        internal static readonly Dictionary<string, object> Statics = new Dictionary<string, object>();
        internal static readonly List<Delegate> Callbacks = new List<Delegate>();
        internal static readonly HashSet<Delegate> Once = new HashSet<Delegate>(); // delayCall and similar: called only once
        internal static int QuietCalls;
        static int events;
        const int MaxEvents = 3000;
        static readonly object gate = new object();

        // ───── Entry points called from stubs injected by the IL rewriter ─────

        /// <summary>Records the call and returns a fake value when the real call must not happen.</summary>
        public static object Hit(string api, int mode, object[] args)
        {
            foreach (var a in args)
                if (a is Delegate d && (api.Contains("::add_") || api.Contains("::set_")))
                    lock (gate) foreach (var one in d.GetInvocationList()) if (!Callbacks.Contains(one)) Callbacks.Add(one);
            if (mode == Quiet) { QuietCalls++; return Fake(api, args); }
            Emit("CALL", mode == Pass ? "pass" : "emulated", api, Caller(), CurrentEntry, string.Join("\u001f", args.Select(Show)));
            return mode == Pass ? null : Fake(api, args);
        }

        public static object GetStatic(string field, RuntimeTypeHandle type)
        {
            lock (gate)
            {
                object v;
                if (Statics.TryGetValue(field, out v)) return v;
            }
            var t = Type.GetTypeFromHandle(type);
            return t != null && t.IsValueType ? Activator.CreateInstance(t) : null;
        }

        public static void SetStatic(object value, string field)
        {
            lock (gate)
            {
                Statics[field] = value;
                if (value is Delegate d)
                    foreach (var one in d.GetInvocationList())
                    {
                        if (!Callbacks.Contains(one)) Callbacks.Add(one);
                        if (field.EndsWith("::delayCall")) Once.Add(one);
                    }
            }
            if (value is Delegate dd)
                Emit("CALL", "emulated", field + " (등록)", Caller(), CurrentEntry, Show(dd));
        }

        /// <summary>Assembly.Load(byte[]) — keeps the hidden DLL, then loads it after it has also been rewritten.</summary>
        public static Assembly LoadBytes(byte[] raw)
        {
            string sha;
            using (var h = SHA256.Create()) sha = BitConverter.ToString(h.ComputeHash(raw ?? new byte[0])).Replace("-", "").ToLowerInvariant();
            Emit("PAYLOAD", sha, (raw == null ? 0 : raw.Length).ToString(), Caller(), CurrentEntry);
            if (raw == null || PayloadLoader == null) return null;
            try { return PayloadLoader(raw); }
            catch (Exception e) { Emit("EXC", e.GetType().FullName, "숨은 DLL 로드 실패: " + e.Message, CurrentEntry, Caller()); return null; }
        }

        /// <summary>MethodBase.Invoke — if the target is dangerous, records it as an emulated call instead of really running it.</summary>
        public static object Invoke(MethodBase m, object target, object[] args)
        {
            if (m == null) return null;
            var api = Api(m);
            Emit("CALL", "pass", "reflect:" + api, Caller(), CurrentEntry, string.Join("\u001f", (args ?? new object[0]).Select(Show)));
            if (IsRunner(m.DeclaringType)) { Emit("TAMPER", "reflect:" + api, Caller(), CurrentEntry); return null; }
            var asmName = m.DeclaringType != null ? m.DeclaringType.Assembly.GetName().Name : "";
            int mode;
            if (!PackageAssemblies.Contains(asmName) && Policy.For(api, m is ConstructorInfo, FirstParam(m), out mode) && mode != Pass)
                return Hit(api, mode, args ?? new object[0]);
            if (asmName.StartsWith("UnityEngine") || asmName.StartsWith("UnityEditor"))
                return Hit(api, Quiet, args ?? new object[0]);
            try { return m.Invoke(target, args); }
            catch (TargetInvocationException e) { throw e.InnerException ?? e; }
        }

        static bool IsRunner(Type t) { return t != null && t.Assembly == typeof(Probe).Assembly; }

        /// <summary>FieldInfo.GetValue/SetValue — the runner's own internal state can't be read or changed.</summary>
        public static object FieldGet(FieldInfo f, object target)
        {
            if (f != null && IsRunner(f.DeclaringType)) { Emit("TAMPER", "reflect:" + f.DeclaringType.FullName + "::" + f.Name, Caller(), CurrentEntry); return null; }
            return f == null ? null : f.GetValue(target);
        }

        public static void FieldSet(FieldInfo f, object target, object value)
        {
            if (f != null && IsRunner(f.DeclaringType)) { Emit("TAMPER", "reflect:" + f.DeclaringType.FullName + "::" + f.Name, Caller(), CurrentEntry); return; }
            if (f != null) f.SetValue(target, value);
        }

        static string FirstParam(MethodBase m)
        {
            var p = m.GetParameters();
            return p.Length > 0 ? p[0].ParameterType.FullName : null;
        }

        internal static string Api(MethodBase m)
        {
            var t = m.DeclaringType;
            return (t == null ? "?" : (t.FullName ?? t.Name)) + "::" + m.Name;
        }

        // ───── The package's own files, as they would be in the project after import ─────

        internal const string ProjectRoot = "C:/Users/sandbox/Project";

        /// <summary>Realistic fake locations for Environment.GetFolderPath, so the run log (and the Startup-folder check) reads like a real PC.</summary>
        static string FakeFolder(string name)
        {
            const string home = @"C:\Users\sandbox";
            switch (name)
            {
                case "ApplicationData": return home + @"\AppData\Roaming";
                case "LocalApplicationData": return home + @"\AppData\Local";
                case "Startup": return home + @"\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup";
                case "CommonStartup": return @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Startup";
                case "StartMenu": return home + @"\AppData\Roaming\Microsoft\Windows\Start Menu";
                case "Programs": return home + @"\AppData\Roaming\Microsoft\Windows\Start Menu\Programs";
                case "CommonApplicationData": return @"C:\ProgramData";
                case "UserProfile": return home;
                case "Desktop": case "DesktopDirectory": return home + @"\Desktop";
                case "MyDocuments": case "Personal": return home + @"\Documents";
                case "MyPictures": return home + @"\Pictures";
                case "MyMusic": return home + @"\Music";
                case "MyVideos": return home + @"\Videos";
                case "Windows": return @"C:\Windows";
                case "System": case "SystemX86": return @"C:\Windows\System32";
                case "ProgramFiles": return @"C:\Program Files";
                case "ProgramFilesX86": return @"C:\Program Files (x86)";
                case "InternetCache": return home + @"\AppData\Local\Microsoft\Windows\INetCache";
                default: return home + @"\" + (string.IsNullOrEmpty(name) ? "Folder" : name);
            }
        }
        static readonly Dictionary<string, string> GuidToPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, string> PathToGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, string> PathToFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        internal static void LoadAssets(string work)
        {
            var list = Path.Combine(work, "assets.txt");
            if (!File.Exists(list)) return;
            var dir = Path.Combine(work, "assets");
            foreach (var l in File.ReadAllLines(list))
            {
                var p = l.Split('\t');
                if (p.Length != 3) continue;
                GuidToPath[p[0]] = p[1];
                PathToGuid[p[1]] = p[0];
                if (p[2].Length > 0 && p[2].IndexOfAny(new[] { '/', '\\', ':' }) < 0) PathToFile[p[1]] = Path.Combine(dir, p[2]);
            }
        }

        /// <summary>"Assets/x.json", "./Assets/x.json" or "C:/Users/sandbox/Project/Assets/x.json" → "Assets/x.json".</summary>
        static string ProjectPath(object o)
        {
            var s = o as string;
            if (string.IsNullOrEmpty(s)) return null;
            s = s.Replace('\\', '/');
            if (s.StartsWith(ProjectRoot + "/", StringComparison.OrdinalIgnoreCase)) s = s.Substring(ProjectRoot.Length + 1);
            while (s.StartsWith("./")) s = s.Substring(2);
            return s;
        }

        static string PackageFile(object o)
        {
            var s = ProjectPath(o);
            string f;
            return s != null && PathToFile.TryGetValue(s, out f) ? f : null;
        }

        // ───── Fake values: plausible enough that the code takes its next step ─────

        static object Fake(string api, object[] a)
        {
            string own;
            switch (api)
            {
                case "UnityEditor.AssetDatabase::GUIDToAssetPath":
                    return a.Length > 0 && a[0] is string g && GuidToPath.TryGetValue(g, out own) ? own : "";
                case "UnityEditor.AssetDatabase::AssetPathToGUID":
                    return a.Length > 0 && ProjectPath(a[0]) is string ap && PathToGuid.TryGetValue(ap, out own) ? own : "";
                case "System.IO.File::ReadAllText":
                    if ((own = PackageFile(a.Length > 0 ? a[0] : null)) != null)
                        return File.ReadAllText(own, a.Length > 1 && a[1] is System.Text.Encoding enc ? enc : System.Text.Encoding.UTF8);
                    // An empty JSON object lets settings readers carry on instead of failing at the parser.
                    return a.Length > 0 && a[0] is string jp && jp.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "{}" : "";
                case "System.IO.File::ReadAllBytes":
                    return (own = PackageFile(a.Length > 0 ? a[0] : null)) != null ? File.ReadAllBytes(own) : new byte[0];
                case "System.IO.File::ReadAllLines":
                    return (own = PackageFile(a.Length > 0 ? a[0] : null)) != null ? File.ReadAllLines(own) : new string[0];
                case "System.IO.Directory::GetCurrentDirectory":
                    return ProjectRoot.Replace('/', '\\');
                case "System.Environment::GetFolderPath":
                    return FakeFolder(a.Length > 0 && a[0] != null ? a[0].ToString() : null);
                case "System.Environment::get_UserName": return "sandbox-user";
                case "System.Environment::get_MachineName": return "SANDBOX-PC";
                case "System.Environment::get_UserDomainName": return "SANDBOX";
                case "System.Environment::GetEnvironmentVariable":
                    return a.Length > 0 && "PATH".Equals(a[0] as string, StringComparison.OrdinalIgnoreCase) ? @"C:\Windows\System32" : @"C:\Users\sandbox\env";
                case "System.Environment::ExpandEnvironmentVariables": return a.Length > 0 ? a[0] : "";
                case "System.Environment::get_CurrentDirectory": return ProjectRoot.Replace('/', '\\');
                case "UnityEngine.Application::get_dataPath": return ProjectRoot + "/Assets";
                case "UnityEngine.Application::get_persistentDataPath": return "C:/Users/sandbox/AppData/LocalLow/Company/Product";
                case "UnityEngine.Application::get_temporaryCachePath": return "C:/Users/sandbox/AppData/Local/Temp/Company/Product";
                case "UnityEngine.Application::get_unityVersion": return "2022.3.22f1";
                case "UnityEngine.Application::get_productName": return "Product";
                case "UnityEditor.EditorApplication::get_applicationContentsPath": return "C:/Program Files/Unity/Editor/Data";
                case "System.IO.File::Exists":
                case "System.IO.Directory::Exists":
                    return true; // Answer "it exists" so the code goes one step further (e.g. a stealer that checks for Chrome's file first).
                case "System.IO.Directory::GetFiles":
                case "System.IO.Directory::GetDirectories":
                case "System.IO.Directory::EnumerateFiles":
                case "System.IO.Directory::EnumerateDirectories":
                case "System.IO.Directory::GetLogicalDrives":
                case "System.Environment::GetLogicalDrives":
                    return new string[0];
                case "System.Net.WebClient::DownloadString":
                case "System.Net.WebClient::UploadString":
                    return "";
                case "System.Net.WebClient::DownloadData":
                case "System.Net.WebClient::UploadData":
                case "System.Net.WebClient::UploadValues":
                case "System.Net.WebClient::UploadFile":
                    return new byte[0];
                case "System.Net.Http.HttpClient::GetStringAsync": return Task.FromResult("");
                case "System.Net.Http.HttpClient::GetByteArrayAsync": return Task.FromResult(new byte[0]);
                case "System.Net.Http.HttpClient::GetAsync":
                case "System.Net.Http.HttpClient::PostAsync":
                case "System.Net.Http.HttpClient::PutAsync":
                case "System.Net.Http.HttpClient::SendAsync":
                    return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("") });
                case "System.Threading.Tasks.Task::Delay": return Task.CompletedTask;
                case "UnityEditor.EditorPrefs::GetString":
                case "UnityEngine.PlayerPrefs::GetString":
                    return a.Length > 1 ? a[1] : "";
            }
            return null;
        }

        // ───── Output ─────

        static string Caller()
        {
            var st = new StackTrace(1, false);
            for (int i = 0; i < st.FrameCount; i++)
            {
                var m = st.GetFrame(i).GetMethod();
                var t = m == null ? null : m.DeclaringType;
                if (t == null || t.Namespace == "Haetae.Runner" || t.Name == "<Haetae>Stubs") continue;
                var asm = t.Assembly.GetName().Name;
                if (!PackageAssemblies.Contains(asm)) continue;
                return asm + "|" + (t.FullName ?? t.Name) + "::" + m.Name;
            }
            return "";
        }

        internal static string Show(object o)
        {
            try
            {
                if (o == null) return "null";
                if (o is string s) return s.Length > 400 ? s.Substring(0, 400) + "…(" + s.Length + "자)" : s;
                if (o is byte[] b) return "byte[" + b.Length + "]";
                if (o is Delegate d) return "delegate " + (d.Method.DeclaringType != null ? d.Method.DeclaringType.FullName + "." : "") + d.Method.Name;
                if (o is ProcessStartInfo psi) return psi.FileName + " " + psi.Arguments;
                if (o is Uri u) return u.ToString();
                if (o is string[] sa) return "[" + string.Join(", ", sa.Take(10)) + (sa.Length > 10 ? ", …" : "") + "]";
                if (o is System.Collections.Specialized.NameValueCollection nv)
                    return string.Join("&", nv.AllKeys.Select(k => k + "=" + nv[k]));
                if (o is HttpContent hc) { try { return Show(hc.ReadAsStringAsync().Result); } catch { return "HttpContent"; } }
                if (o is HttpRequestMessage rm) return rm.Method + " " + rm.RequestUri + (rm.Content != null ? " " + Show(rm.Content) : "");
                var t = o.GetType();
                if (t.IsPrimitive || t.IsEnum || o is decimal || o is Guid) return o.ToString();
                if (o is MethodBase mb) return Api(mb);
                if (o is Type ty) return ty.FullName;
                return t.FullName;
            }
            catch { return "?"; }
        }

        internal static void Emit(params string[] fields)
        {
            lock (gate)
            {
                if (events >= MaxEvents) return;
                events++;
                Out.WriteLine(Nonce + "\t" + string.Join("\t", fields.Select(Escape)));
                Out.Flush();
            }
        }

        static string Escape(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }
    }
}
