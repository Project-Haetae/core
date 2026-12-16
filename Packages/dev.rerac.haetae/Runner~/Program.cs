// Haetae sandbox runner. The editor compiles this at runtime and launches it inside an AppContainer (no network, file access limited to the work folder) plus a Job object (no child processes, memory limit).
// It rewrites the package code and invokes the points Unity would call automatically after import, one by one, recording what the code tries to do.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Mono.Cecil;

namespace Haetae.Runner
{
    static class Program
    {
        static string work;
        static SandboxContext alc;
        static Instrumenter inst;
        static readonly Dictionary<string, byte[]> rewritten = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        static readonly List<Assembly> loaded = new List<Assembly>();
        static readonly List<string> importedPaths = new List<string>();
        const int EntryTimeoutMs = 3000;

        static int Main(string[] args)
        {
            work = Path.GetFullPath(args.Length > 0 ? args[0] : ".");
            var stdout = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
            Probe.Out = stdout;
            // Every line is prefixed with the tag the host gave us, so lines the package code prints itself can be told apart.
            Probe.Nonce = Environment.GetEnvironmentVariable("HAETAE_NONCE") ?? "";
            Environment.SetEnvironmentVariable("HAETAE_NONCE", null);
            Console.SetOut(TextWriter.Null);   // Output printed by the package would break the protocol
            Console.SetError(TextWriter.Null);
            // A crash on another thread still ends the process; report it as an error and close the run cleanly.
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                Probe.Emit("EXC", (e.ExceptionObject as Exception)?.GetType().FullName ?? "?", Msg(e.ExceptionObject as Exception), Probe.CurrentEntry, "unhandled");
                Probe.Emit("DONE", Probe.QuietCalls.ToString());
                stdout.Flush();
                Environment.Exit(0);
            };
            TaskScheduler.UnobservedTaskException += (s, e) => { e.SetObserved(); };

            try { Run(); }
            catch (Exception e) { Probe.Emit("FATAL", e.GetType().FullName, e.ToString()); }
            Probe.Emit("DONE", Probe.QuietCalls.ToString());
            stdout.Flush();
            Environment.Exit(0); // End even if a thread is still running.
            return 0;
        }

        static void Run()
        {
            var pkgDir = Path.Combine(work, "pkg");
            // refs.txt: one DLL path per line (Unity, the SDK, the project's other assemblies). For Cecil, lines starting with "dir:" are only search folders.
            var refs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var searchDirs = new List<string>();
            var refList = Path.Combine(work, "refs.txt");
            if (File.Exists(refList))
                foreach (var l in File.ReadAllLines(refList))
                {
                    if (l.StartsWith("dir:")) { searchDirs.Add(l.Substring(4)); continue; }
                    if (l.Length == 0) continue;
                    var n = Path.GetFileNameWithoutExtension(l);
                    if (!refs.ContainsKey(n)) refs[n] = l;
                }
            Probe.LoadAssets(work);
            var paths = Path.Combine(work, "paths.txt");
            if (File.Exists(paths)) importedPaths.AddRange(File.ReadAllLines(paths).Where(l => l.Length > 0));

            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(pkgDir);
            foreach (var d in refs.Values.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase)) resolver.AddSearchDirectory(d);
            foreach (var d in searchDirs) resolver.AddSearchDirectory(d);
            resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(object).Assembly.Location));

            var files = Directory.Exists(pkgDir) ? Directory.GetFiles(pkgDir, "*.dll") : new string[0];
            foreach (var f in files)
            {
                try { Probe.PackageAssemblies.Add(AssemblyName.GetAssemblyName(f).Name); }
                catch { Probe.Emit("SKIP", Path.GetFileName(f), "관리 코드(.NET)가 아니라 실행해 볼 수 없음"); }
            }
            inst = new Instrumenter(resolver, Probe.PackageAssemblies);
            foreach (var f in files)
            {
                string name;
                try { name = AssemblyName.GetAssemblyName(f).Name; } catch { continue; }
                try { rewritten[name] = inst.Rewrite(File.ReadAllBytes(f)); }
                catch (Exception e) { Probe.Emit("SKIP", Path.GetFileName(f), "코드를 바꿔 끼우지 못함: " + Msg(e)); }
            }
            Probe.Emit("INFO", "rewritten", inst.Rewritten.ToString(), inst.Skipped.ToString());

            alc = new SandboxContext(refs);
            Probe.PayloadLoader = LoadPayload;
            foreach (var name in rewritten.Keys.ToList())
            {
                try { loaded.Add(alc.LoadFromAssemblyName(new AssemblyName(name))); }
                catch (Exception e) { Probe.Emit("SKIP", name, "불러오지 못함: " + Msg(e)); }
            }

            // Order Unity follows after import: static constructors ([InitializeOnLoad]) → [InitializeOnLoadMethod] → [DidReloadScripts] → postprocessors → callbacks
            foreach (var t in AllTypes())
                if (HasAttr(t, "InitializeOnLoadAttribute"))
                    RunEntry("자동 실행 ([InitializeOnLoad])", t.FullName, () => RuntimeHelpers.RunClassConstructor(t.TypeHandle));

            foreach (var phase in new[] {
                new { Attr = "InitializeOnLoadMethodAttribute", Label = "자동 실행 ([InitializeOnLoadMethod])" },
                new { Attr = "RuntimeInitializeOnLoadMethodAttribute", Label = "플레이 시작 시 ([RuntimeInitializeOnLoadMethod])" },
                new { Attr = "DidReloadScriptsAttribute", Label = "자동 실행 ([DidReloadScripts])" },
            })
                foreach (var m in AllStaticMethods())
                    if (HasAttr(m, phase.Attr) && m.GetParameters().Length == 0)
                        RunEntry(phase.Label, Api(m), () => m.Invoke(null, null));

            var assetArgs = new object[] { importedPaths.ToArray(), new string[0], new string[0], new string[0] };
            foreach (var t in AllTypes())
            {
                if (!DerivesFrom(t, "UnityEditor.AssetPostprocessor")) continue;
                var m = t.GetMethod("OnPostprocessAllAssets", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (m != null && m.GetParameters().Length >= 4)
                {
                    var a = assetArgs.Concat(Enumerable.Repeat((object)false, m.GetParameters().Length - 4)).ToArray();
                    RunEntry("가져온 직후 (AssetPostprocessor)", Api(m), () => m.Invoke(null, a));
                }
            }

            // Registered EditorApplication.update / delayCall and similar: called three times, like a few editor frames.
            for (int round = 0; round < 3; round++)
            {
                List<Delegate> cbs;
                lock (Probe.Callbacks) cbs = Probe.Callbacks.Distinct().Where(d => round == 0 || !Probe.Once.Contains(d)).ToList();
                foreach (var d in cbs)
                {
                    var ps = d.Method.GetParameters();
                    var a = ps.Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
                    RunEntry("등록된 콜백 (에디터가 나중에 호출)", Probe.Show(d), () => d.DynamicInvoke(a));
                }
            }

            // Menus run only when the user clicks them, so they get their own phase.
            foreach (var m in AllStaticMethods())
            {
                var attr = m.GetCustomAttributesData().FirstOrDefault(c => c.AttributeType.Name == "MenuItem");
                if (attr == null || m.GetParameters().Length != 0) continue;
                if (attr.ConstructorArguments.Count > 1 && attr.ConstructorArguments[1].Value is bool v && v) continue;
                var label = attr.ConstructorArguments.Count > 0 ? attr.ConstructorArguments[0].Value as string : m.Name;
                RunEntry("메뉴를 눌렀을 때: " + label, Api(m), () => m.Invoke(null, null));
            }
        }

        static void RunEntry(string phase, string name, Action body)
        {
            Probe.CurrentEntry = phase + "\u001f" + name;
            Probe.Emit("ENTRY", phase, name);
            Exception err = null;
            var th = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(EditorLikeContext.Instance);
                try
                {
                    body();
                }
                catch (Exception e)
                {
                    while ((e is TargetInvocationException || e is TypeInitializationException) && e.InnerException != null) e = e.InnerException;
                    err = e;
                }
            }, 16 << 20) { IsBackground = true };
            th.Start();
            if (!th.Join(EntryTimeoutMs)) { Probe.Emit("TIMEOUT", phase, name); return; }
            if (err != null) Probe.Emit("EXC", err.GetType().FullName, Msg(err), Probe.CurrentEntry, Frame(err));
            Thread.Sleep(50); // Briefly wait for fire-and-forget Tasks to start.
        }

        static Assembly LoadPayload(byte[] raw)
        {
            AssemblyDefinition def;
            try { def = AssemblyDefinition.ReadAssembly(new MemoryStream(raw)); }
            catch { Probe.Emit("SKIP", "숨은 DLL", "관리 코드(.NET)가 아니라 실행해 볼 수 없음"); return null; }
            var name = def.Name.Name;
            Probe.PackageAssemblies.Add(name);
            rewritten[name] = inst.Rewrite(raw);
            var asm = alc.LoadFromAssemblyName(new AssemblyName(name));
            loaded.Add(asm);
            return asm;
        }

        sealed class SandboxContext : AssemblyLoadContext
        {
            readonly Dictionary<string, string> refs;
            public SandboxContext(Dictionary<string, string> refs) : base("haetae") { this.refs = refs; }

            protected override Assembly Load(AssemblyName name)
            {
                byte[] bytes;
                if (rewritten.TryGetValue(name.Name, out bytes)) return LoadFromStream(new MemoryStream(bytes));
                if (name.Name == typeof(Probe).Assembly.GetName().Name) return typeof(Probe).Assembly;
                string p;
                if (refs.TryGetValue(name.Name, out p) && File.Exists(p)) return LoadFromAssemblyPath(p);
                return null; // mscorlib, System, ... come from .NET 6 itself (facades).
            }
        }

        // ───── helpers ─────

        static IEnumerable<Type> AllTypes()
        {
            foreach (var a in loaded.ToList())
            {
                Type[] ts;
                try { ts = a.GetTypes(); }
                catch (ReflectionTypeLoadException e) { ts = e.Types.Where(t => t != null).ToArray(); }
                catch { continue; }
                foreach (var t in ts) if (t.Name != "<Haetae>Stubs") yield return t;
            }
        }

        static IEnumerable<MethodInfo> AllStaticMethods()
        {
            foreach (var t in AllTypes())
            {
                MethodInfo[] ms;
                try { ms = t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); }
                catch { continue; }
                foreach (var m in ms) if (!m.ContainsGenericParameters) yield return m;
            }
        }

        static bool HasAttr(MemberInfo m, string name)
        {
            try { return m.GetCustomAttributesData().Any(c => c.AttributeType.Name == name); }
            catch { return false; }
        }

        static bool DerivesFrom(Type t, string full)
        {
            try { for (var b = t.BaseType; b != null; b = b.BaseType) if (b.FullName == full) return true; }
            catch { }
            return false;
        }

        static string Api(MethodBase m) { return Probe.Api(m); }

        /// <summary>
        /// Like Unity's main-thread context: an exception thrown after an await in an "async void" method is reported, not fatal.
        /// Without it, .NET ends the whole process on such an exception, while Unity only logs it.
        /// </summary>
        sealed class EditorLikeContext : SynchronizationContext
        {
            public static readonly EditorLikeContext Instance = new EditorLikeContext();
            public override void Post(SendOrPostCallback d, object state)
            {
                ThreadPool.QueueUserWorkItem(_ => Run(d, state));
            }
            public override void Send(SendOrPostCallback d, object state) { Run(d, state); }
            static void Run(SendOrPostCallback d, object state)
            {
                var prev = Current;
                SetSynchronizationContext(Instance);
                try { d(state); }
                catch (Exception e)
                {
                    while ((e is TargetInvocationException || e is TypeInitializationException) && e.InnerException != null) e = e.InnerException;
                    Probe.Emit("EXC", e.GetType().FullName, Msg(e), Probe.CurrentEntry, Frame(e));
                }
                finally { SetSynchronizationContext(prev); }
            }
            public override SynchronizationContext CreateCopy() { return this; }
        }

        static string Msg(Exception e) { return e == null ? "" : e.Message.Length > 300 ? e.Message.Substring(0, 300) : e.Message; }

        static string Frame(Exception e)
        {
            try
            {
                var st = new System.Diagnostics.StackTrace(e, false);
                for (int i = 0; i < st.FrameCount; i++)
                {
                    var m = st.GetFrame(i).GetMethod();
                    var dt = m?.DeclaringType;
                    if (dt == null || dt.Name == "<Haetae>Stubs") continue;
                    var an = dt.Assembly.GetName().Name;
                    if (Probe.PackageAssemblies.Contains(an)) return an + "|" + dt.FullName + "::" + m.Name;
                }
            }
            catch { }
            return "";
        }
    }
}
