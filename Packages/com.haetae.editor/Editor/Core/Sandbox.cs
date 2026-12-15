using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Haetae
{
    /// <summary>
    /// Launches a process in a Windows AppContainer + Job object.
    ///  - AppContainer with no capabilities: no internet or local network; files readable only from world-readable locations (Program Files, Windows)
    ///    and from folders explicitly granted here. User documents, the desktop, browser data and so on are out of reach.
    ///  - Job: one process only (no child processes), a memory limit, and everything is killed when the handle closes.
    /// </summary>
    public static class Sandbox
    {
        public const string ContainerName = "haetae.sandbox";
        const int MaxLineChars = 16 * 1024;
        const long MaxOutputChars = 16L << 20;

        public sealed class Result
        {
            public int ExitCode;
            public bool TimedOut;
            public bool Contained;
            public double Seconds;
        }

        public static bool Supported
        {
            get { return Environment.OSVersion.Platform == PlatformID.Win32NT && Environment.OSVersion.Version.Major >= 10; }
        }

        /// <summary>
        /// contain=false runs it as a normal process (used only for trusted tools such as compiling our own runner).
        /// grantRead/grantWrite are folders this container may read/write; they are granted ahead of time with icacls.
        /// </summary>
        public static Result Run(string exe, string args, string cwd, IDictionary<string, string> env,
                                 IEnumerable<string> grantRead, IEnumerable<string> grantWrite,
                                 bool contain, int timeoutMs, long memoryBytes, Action<string> onLine)
        {
            var sw = Stopwatch.StartNew();
            IntPtr sid = IntPtr.Zero;
            if (contain)
            {
                sid = ContainerSid();
                var sidStr = SidString(sid);
                foreach (var d in grantRead ?? new string[0]) Grant(d, sidStr, "(OI)(CI)RX");
                foreach (var d in grantWrite ?? new string[0]) Grant(d, sidStr, "(OI)(CI)M");
            }

            IntPtr job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) throw new Win32Exception();
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.Basic.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION
                                    | JOB_OBJECT_LIMIT_ACTIVE_PROCESS | (memoryBytes > 0 ? JOB_OBJECT_LIMIT_JOB_MEMORY : 0);
            info.Basic.ActiveProcessLimit = 1;
            info.JobMemoryLimit = (UIntPtr)(ulong)Math.Max(0, memoryBytes);
            int infoSize = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
            if (!SetInformationJobObject(job, 9 /*ExtendedLimitInformation*/, ref info, infoSize)) throw new Win32Exception();

            // stdout pipe (stderr goes to NUL)
            var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES)), bInheritHandle = 1 };
            IntPtr readPipe, writePipe;
            if (!CreatePipe(out readPipe, out writePipe, ref sa, 1 << 16)) throw new Win32Exception();
            SetHandleInformation(readPipe, HANDLE_FLAG_INHERIT, 0);
            IntPtr nul = CreateFileW("NUL", GENERIC_READ | GENERIC_WRITE, 3, ref sa, OPEN_EXISTING, 0, IntPtr.Zero);

            IntPtr attrList = IntPtr.Zero, capsPtr = IntPtr.Zero, childPolicy = IntPtr.Zero, handleList = IntPtr.Zero, envBlock = IntPtr.Zero;
            var pi = new PROCESS_INFORMATION();
            try
            {
                var si = new STARTUPINFOEX();
                si.StartupInfo.cb = Marshal.SizeOf(typeof(STARTUPINFOEX));
                si.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
                si.StartupInfo.hStdInput = nul;
                si.StartupInfo.hStdOutput = writePipe;
                si.StartupInfo.hStdError = nul; // the runtime prints its own crash text here; it is not part of the protocol

                int attrCount = contain ? 3 : 1;
                IntPtr size = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, attrCount, 0, ref size);
                attrList = Marshal.AllocHGlobal(size);
                if (!InitializeProcThreadAttributeList(attrList, attrCount, 0, ref size)) throw new Win32Exception();

                // Pass on only the handles we need (no stray handles from the editor).
                handleList = Marshal.AllocHGlobal(IntPtr.Size * 2);
                Marshal.WriteIntPtr(handleList, 0, writePipe);
                Marshal.WriteIntPtr(handleList, IntPtr.Size, nul);
                if (!UpdateProcThreadAttribute(attrList, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handleList, (IntPtr)(IntPtr.Size * 2), IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception();

                if (contain)
                {
                    var caps = new SECURITY_CAPABILITIES { AppContainerSid = sid, Capabilities = IntPtr.Zero, CapabilityCount = 0 };
                    capsPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(SECURITY_CAPABILITIES)));
                    Marshal.StructureToPtr(caps, capsPtr, false);
                    if (!UpdateProcThreadAttribute(attrList, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES, capsPtr, (IntPtr)Marshal.SizeOf(typeof(SECURITY_CAPABILITIES)), IntPtr.Zero, IntPtr.Zero))
                        throw new Win32Exception();
                    childPolicy = Marshal.AllocHGlobal(4);
                    Marshal.WriteInt32(childPolicy, 1 /*PROCESS_CREATION_CHILD_PROCESS_RESTRICTED*/);
                    if (!UpdateProcThreadAttribute(attrList, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_CHILD_PROCESS_POLICY, childPolicy, (IntPtr)4, IntPtr.Zero, IntPtr.Zero))
                        throw new Win32Exception();
                }
                si.lpAttributeList = attrList;

                var cmd = new StringBuilder(Quote(exe) + " " + args);
                envBlock = EnvBlock(env);
                // No console at all (DETACHED): the sandbox cannot create a console host, so output goes through the pipe only.
                uint flags = EXTENDED_STARTUPINFO_PRESENT | CREATE_SUSPENDED | DETACHED_PROCESS | CREATE_UNICODE_ENVIRONMENT;
                if (!CreateProcessW(exe, cmd, IntPtr.Zero, IntPtr.Zero, true, flags, envBlock, cwd, ref si, out pi))
                    throw new Win32Exception();
                if (!AssignProcessToJobObject(job, pi.hProcess))
                {
                    var e = new Win32Exception();
                    TerminateProcess(pi.hProcess, 1);
                    throw e;
                }
                ResumeThread(pi.hThread);
            }
            finally
            {
                CloseHandle(writePipe);
                if (nul != IntPtr.Zero && nul != (IntPtr)(-1)) CloseHandle(nul);
                if (attrList != IntPtr.Zero) { DeleteProcThreadAttributeList(attrList); Marshal.FreeHGlobal(attrList); }
                if (capsPtr != IntPtr.Zero) Marshal.FreeHGlobal(capsPtr);
                if (childPolicy != IntPtr.Zero) Marshal.FreeHGlobal(childPolicy);
                if (handleList != IntPtr.Zero) Marshal.FreeHGlobal(handleList);
                if (sid != IntPtr.Zero) FreeSid(sid);
                if (envBlock != IntPtr.Zero) Marshal.FreeHGlobal(envBlock);
            }

            // Read the output on a separate thread so a full pipe can't stall it.
            var reader = new Thread(() =>
            {
                using (var fs = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(readPipe, true), FileAccess.Read, 4096))
                using (var sr = new StreamReader(fs, new UTF8Encoding(false)))
                {
                    // The other side is untrusted: cap line length and total size so it can't exhaust the editor's memory.
                    var sb = new StringBuilder();
                    long total = 0;
                    var buf = new char[4096];
                    try
                    {
                        int n;
                        while ((n = sr.Read(buf, 0, buf.Length)) > 0)
                        {
                            total += n;
                            if (total > MaxOutputChars) { TerminateJobObject(job, 2); break; }
                            for (int i = 0; i < n; i++)
                            {
                                var ch = buf[i];
                                if (ch == '\n')
                                {
                                    if (onLine != null) onLine(sb.ToString().TrimEnd('\r'));
                                    sb.Length = 0;
                                }
                                else if (sb.Length < MaxLineChars) sb.Append(ch);
                            }
                        }
                        if (sb.Length > 0 && onLine != null) onLine(sb.ToString());
                    }
                    catch (IOException) { }
                }
            }) { IsBackground = true };
            reader.Start();

            var res = new Result { Contained = contain };
            uint w = WaitForSingleObject(pi.hProcess, (uint)Math.Max(1, timeoutMs));
            if (w != 0) { res.TimedOut = true; TerminateJobObject(job, 1); WaitForSingleObject(pi.hProcess, 5000); }
            uint code;
            GetExitCodeProcess(pi.hProcess, out code);
            res.ExitCode = (int)code;
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            TerminateJobObject(job, 0);   // anything left in the job is killed
            reader.Join(5000);
            CloseHandle(job);
            res.Seconds = sw.Elapsed.TotalSeconds;
            return res;
        }

        static IntPtr ContainerSid()
        {
            IntPtr sid;
            int hr = CreateAppContainerProfile(ContainerName, "Haetae sandbox", "Haetae package sandbox (no capabilities)", IntPtr.Zero, 0, out sid);
            if (hr == unchecked((int)0x800700B7)) // already exists
                hr = DeriveAppContainerSidFromAppContainerName(ContainerName, out sid);
            if (hr != 0) throw new Win32Exception(hr, Loc.T("AppContainer를 만들지 못했습니다 (0x") + hr.ToString("X8") + ")");
            return sid;
        }

        static string SidString(IntPtr sid)
        {
            IntPtr s;
            if (!ConvertSidToStringSidW(sid, out s)) throw new Win32Exception();
            var r = Marshal.PtrToStringUni(s);
            LocalFree(s);
            return r;
        }

        static void Grant(string dir, string sid, string rights)
        {
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"),
                Quote(dir.TrimEnd('\\', '/')) + " /grant *" + sid + ":" + rights + " /T /Q /C")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var p = Process.Start(psi))
            {
                p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
                p.WaitForExit(30000);
                if (p.ExitCode != 0) throw new Exception(Loc.T("폴더 권한을 설정하지 못했습니다: ") + dir);
            }
        }

        static string Quote(string s) { return "\"" + s + "\""; }

        static IntPtr EnvBlock(IDictionary<string, string> env)
        {
            var sb = new StringBuilder();
            var keys = new List<string>(env.Keys);
            keys.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (var k in keys) sb.Append(k).Append('=').Append(env[k]).Append('\0');
            sb.Append('\0');
            return Marshal.StringToHGlobalUni(sb.ToString());
        }

        // ───── Win32 ─────
        const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000, CREATE_SUSPENDED = 0x4, DETACHED_PROCESS = 0x8, CREATE_UNICODE_ENVIRONMENT = 0x400;
        const int STARTF_USESTDHANDLES = 0x100;
        const int PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002;
        const int PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES = 0x00020009;
        const int PROC_THREAD_ATTRIBUTE_CHILD_PROCESS_POLICY = 0x0002000E;
        const uint JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 0x8, JOB_OBJECT_LIMIT_JOB_MEMORY = 0x200,
                   JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION = 0x400, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
        const uint HANDLE_FLAG_INHERIT = 1, GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, OPEN_EXISTING = 3;

        [StructLayout(LayoutKind.Sequential)]
        struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public int bInheritHandle; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb; public IntPtr lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr lpAttributeList; }

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

        [StructLayout(LayoutKind.Sequential)]
        struct SECURITY_CAPABILITIES { public IntPtr AppContainerSid; public IntPtr Capabilities; public int CapabilityCount; public int Reserved; }

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit;
            public UIntPtr Affinity; public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS { public ulong a, b, c, d, e, f; }

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION Basic; public IO_COUNTERS Io;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
        static extern int CreateAppContainerProfile(string name, string display, string desc, IntPtr caps, int count, out IntPtr sid);
        [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
        static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);
        [DllImport("advapi32.dll")] static extern IntPtr FreeSid(IntPtr sid);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr str);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateJobObject(IntPtr sa, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetInformationJobObject(IntPtr job, int cls, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int len);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateJobObject(IntPtr job, uint code);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateProcess(IntPtr p, uint code);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool CreatePipe(out IntPtr r, out IntPtr w, ref SECURITY_ATTRIBUTES sa, int size);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetHandleInformation(IntPtr h, uint mask, uint flags);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateFileW(string name, uint access, uint share, ref SECURITY_ATTRIBUTES sa, uint disp, uint flags, IntPtr tmpl);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attr, IntPtr value, IntPtr size, IntPtr prev, IntPtr retSize);
        [DllImport("kernel32.dll")] static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcessW(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags,
                                          IntPtr env, string cwd, ref STARTUPINFOEX si, out PROCESS_INFORMATION pi);
        [DllImport("kernel32.dll")] static extern uint ResumeThread(IntPtr t);
        [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr h, out uint code);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    }
}
