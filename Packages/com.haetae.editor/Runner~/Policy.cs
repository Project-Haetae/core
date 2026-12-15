using System.Text.RegularExpressions;

namespace Haetae.Runner
{
    /// <summary>
    /// Decides what to do with each .NET API call.
    ///  Emulate: never actually performed; only recorded, and a fake value is returned.
    ///  Pass:    recorded and then actually performed (harmless calls such as Base64 decoding or type lookups).
    /// </summary>
    static class Policy
    {
        static readonly Regex EmulateRx = new Regex(string.Join("|", new[]
        {
            @"^System\.Diagnostics\.Process(::|$)",
            @"^System\.Net\.(WebClient|HttpWebRequest|WebRequest|FtpWebRequest|Dns|HttpListener|Sockets\.|WebSockets\.|NetworkInformation\.|Http\.HttpClient|Http\.HttpMessageInvoker|Mail\.)",
            @"^Microsoft\.Win32\.",
            @"^System\.IO\.(File|Directory|FileInfo|DirectoryInfo|DriveInfo|FileSystemWatcher)::",
            @"^System\.Environment::(GetFolderPath|get_UserName|get_MachineName|get_UserDomainName|GetEnvironmentVariable|GetEnvironmentVariables|ExpandEnvironmentVariables|SetEnvironmentVariable|Exit|FailFast|GetLogicalDrives|get_CurrentDirectory|set_CurrentDirectory|get_CommandLine)$",
            @"^System\.Reflection\.Assembly::(LoadFrom|LoadFile|UnsafeLoadFrom|LoadWithPartialName)$",
            @"^System\.AppDomain::(ExecuteAssembly\w*|CreateDomain|Load)$",
            @"^System\.Reflection\.Emit\.",
            @"^Microsoft\.CSharp\.CSharpCodeProvider",
            @"^System\.CodeDom\.Compiler\.",
            @"^System\.Runtime\.InteropServices\.Marshal::(GetDelegateForFunctionPointer|AllocHGlobal|Copy|Write\w+|Read\w+|PtrToString\w+|GetFunctionPointerForDelegate)$",
            @"^System\.Runtime\.InteropServices\.NativeLibrary::",
            @"^System\.Security\.Cryptography\.ProtectedData::",
            @"^System\.Windows\.Forms\.Clipboard::",
            @"^System\.Windows\.Clipboard::",
            @"^System\.Threading\.Thread::Sleep$",
            @"^System\.Threading\.Tasks\.Task::Delay$",
            @"^System\.Console::(ReadLine|ReadKey|Read)$",
        }), RegexOptions.Compiled);

        static readonly Regex PassRx = new Regex(string.Join("|", new[]
        {
            @"^System\.Diagnostics\.ProcessStartInfo::(\.ctor|set_FileName|set_Arguments|set_Verb)$",
            @"^System\.Convert::FromBase64String$",
            @"^System\.Type::GetType$",
            @"^System\.Activator::CreateInstance$",
            @"^System\.Delegate::CreateDelegate$",
            @"^System\.Reflection\.MethodInfo::CreateDelegate$",
            @"^System\.Reflection\.Assembly::(Load|GetType)$",
            @"^System\.Threading\.Thread::(\.ctor|Start)$",
            @"^System\.Text\.Encoding::GetString$",
            @"^System\.Net\.Http\.(StringContent|FormUrlEncodedContent|MultipartFormDataContent|ByteArrayContent|HttpRequestMessage)::\.ctor$",
        }), RegexOptions.Compiled);

        // Readers and writers that take a file path (constructors whose first argument is a string) are emulated.
        static readonly Regex PathCtorRx = new Regex(@"^System\.IO\.(FileStream|StreamWriter|StreamReader|BinaryWriter)::\.ctor$", RegexOptions.Compiled);

        // Setting up a client sends nothing, so it really happens. Sending (SendAsync, GetAsync ...) stays emulated.
        static readonly Regex SetupRx = new Regex(@"^System\.Net\.Http\.(HttpClient|HttpClientHandler|SocketsHttpHandler|Headers\.\w+)::(\.ctor|get_\w+|set_\w+|Add|TryAddWithoutValidation|Remove|Clear|Contains)$", RegexOptions.Compiled);

        public static bool For(string api, bool isCtor, string firstParamType, out int mode)
        {
            mode = Probe.Emulate;
            if (SetupRx.IsMatch(api)) { mode = Probe.Quiet; return false; }
            if (PathCtorRx.IsMatch(api)) return firstParamType == "System.String";
            if (EmulateRx.IsMatch(api)) { mode = api.EndsWith("::Sleep") || api.EndsWith("::Delay") || api.EndsWith("::GetCurrentDirectory") || api.EndsWith("::get_CurrentDirectory") ? Probe.Quiet : Probe.Emulate; return true; }
            if (PassRx.IsMatch(api)) { mode = Probe.Pass; return true; }
            return false;
        }

        /// <summary>Unity calls are mostly emulated without logging. Only the interesting ones are recorded.</summary>
        static readonly Regex UnityInterestingRx = new Regex(string.Join("|", new[]
        {
            @"^UnityEngine\.Networking\.",
            @"^BestHTTP\.(HTTPRequest::(\.ctor|Send|AddField|AddBinaryData|set_RawData|set_Uri)|HTTPManager::SendRequest|WebSocket\.WebSocket::(\.ctor|Open|Send)|ServerSentEvents\.EventSource::(\.ctor|Open)|SocketIO\w*\.|SignalR\w*\.)",
            @"^UnityEngine\.WWW(::|$)",
            @"^UnityEngine\.Application::(OpenURL|Quit)$",
            @"^UnityEditor\.EditorUtility::(OpenWithDefaultApp|RevealInFinder|DisplayDialog\w*)$",
            @"^UnityEditor\.PackageManager\.",
            @"^UnityEditor\.PlayerSettings::Set",
            @"^UnityEditor\.EditorPrefs::",
            @"^UnityEngine\.PlayerPrefs::",
            @"^UnityEngine\.Debug::Log",
            @"^UnityEditor\.AssetDatabase::(DeleteAsset|MoveAsset|MoveAssetToTrash|ImportPackage|ExportPackage|CopyAsset)$",
            @"^UnityEditor\.EditorApplication::(Exit|OpenProject|ExecuteMenuItem)$",
            @"^UnityEditor\.FileUtil::",
            @"::add_",
        }), RegexOptions.Compiled);

        public static int ForUnity(string api) { return UnityInterestingRx.IsMatch(api) ? Probe.Emulate : Probe.Quiet; }
    }
}
