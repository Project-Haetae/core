using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Haetae
{
    public sealed class Rule
    {
        public string Id;
        public Severity Severity;
        public Category Category;
        readonly string title, detail; // Korean source text: translated when read
        public string Title { get { return Loc.T(title); } }
        public string Detail { get { return detail == null ? null : Loc.T(detail); } }
        public Regex Pattern;

        public Rule(string id, Severity sev, Category cat, string pattern, string title, string detail)
        {
            Id = id; Severity = sev; Category = cat; this.title = title; this.detail = detail;
            Pattern = new Regex(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant);
        }
    }

    /// <summary>
    /// 탐지 규칙. 정상 도구도 흔히 쓰는 기능은 낮게, 악성 코드에서 주로 보이는 기능은 높게 잡는다.
    /// 등급은 "이것만으로 악성"이 아니라 "직접 확인해 볼 가치"를 뜻한다.
    /// </summary>
    public static class Rules
    {
        const Severity I = Severity.Info, L = Severity.Low, M = Severity.Medium, H = Severity.High;

        /// <summary>주석과 문자열을 지운 C# 코드에 적용.</summary>
        public static readonly Rule[] Code =
        {
            // 자동 실행
            new Rule("auto.initonload", L, Category.AutoRun, @"\[\s*(UnityEditor\.)?InitializeOnLoad(Attribute)?\s*[\]\(,]",
                "에디터가 켜질 때 자동 실행", "[InitializeOnLoad]: 가져온 뒤 컴파일이 끝나면, 아무것도 누르지 않아도 실행됩니다."),
            new Rule("auto.initonloadmethod", L, Category.AutoRun, @"\[\s*(UnityEditor\.)?InitializeOnLoadMethod",
                "에디터가 켜질 때 자동 실행", "[InitializeOnLoadMethod]: 컴파일 직후 저절로 호출됩니다."),
            new Rule("auto.didreload", L, Category.AutoRun, @"\[\s*(UnityEditor\.Callbacks\.)?DidReloadScripts",
                "스크립트 컴파일 직후 자동 실행", "[DidReloadScripts]: 컴파일이 끝날 때마다 호출됩니다."),
            new Rule("auto.postprocessor", L, Category.AutoRun, @":\s*(UnityEditor\.)?AssetPostprocessor\b",
                "에셋을 가져올 때마다 자동 실행", "AssetPostprocessor: 프로젝트에 파일이 들어올 때마다 호출됩니다."),
            new Rule("auto.editorupdate", L, Category.AutoRun, @"EditorApplication\s*\.\s*(update|delayCall|projectChanged|hierarchyChanged)\s*\+?=",
                "에디터 이벤트에 상주", "EditorApplication 이벤트에 등록해 계속 실행됩니다."),
            new Rule("auto.importer", L, Category.AutoRun, @":\s*(UnityEditor\s*\.\s*AssetImporters\s*\.\s*)?ScriptedImporter\b|\[\s*(UnityEditor\s*\.\s*AssetImporters\s*\.\s*)?ScriptedImporter\s*\(",
                "파일을 가져올 때마다 자동 실행", "ScriptedImporter: 정해 둔 확장자의 파일이 프로젝트에 들어올 때마다 호출됩니다."),
            new Rule("auto.modproc", L, Category.AutoRun, @":\s*(UnityEditor\s*\.\s*)?AssetModificationProcessor\b",
                "저장·이동·삭제할 때마다 자동 실행", "AssetModificationProcessor: 에셋을 저장하거나 옮길 때마다 호출됩니다."),
            new Rule("auto.build", L, Category.AutoRun, @"\b(IPreprocessBuildWithReport|IPostprocessBuildWithReport|IProcessSceneWithReport|IPreprocessBuild|IPostprocessBuild|IProcessScene|IPreprocessShaders|IVRCSDK\w*Callback)\b|\[\s*(UnityEditor\s*\.\s*Callbacks\s*\.\s*)?PostProcess(Build|Scene)\b",
                "빌드·업로드할 때 자동 실행", "빌드하거나 VRChat에 업로드할 때마다 호출됩니다. 아바타·월드 최적화 도구도 흔히 씁니다."),
            new Rule("auto.openasset", L, Category.AutoRun, @"\[\s*(UnityEditor\s*\.\s*Callbacks\s*\.\s*)?OnOpenAsset\b",
                "에셋을 열 때 자동 실행", "[OnOpenAsset]: 프로젝트 창에서 에셋을 더블 클릭할 때 호출됩니다."),
            new Rule("auto.playmode", L, Category.AutoRun, @"\[\s*(UnityEngine\s*\.\s*)?RuntimeInitializeOnLoadMethod\b|\[\s*(UnityEditor\s*\.\s*)?InitializeOnEnterPlayMode\b",
                "플레이를 누르면 자동 실행", "플레이 모드에 들어갈 때 저절로 호출됩니다."),
            // ScriptableObject는 에셋으로 불러오는 순간 OnEnable이 불린다(에디터에서도). 패키지에 그 에셋이 같이 들어 있으면 가져오자마자 실행된다.
            new Rule("auto.soenable", L, Category.AutoRun, @":\s*(UnityEngine\s*\.\s*)?(ScriptableObject|ScriptableSingleton\s*<[^>]*>)\s*[\{,\r\n][\s\S]*?\bvoid\s+(OnEnable|OnValidate|Awake)\s*\(",
                "에셋을 불러올 때 자동 실행", "ScriptableObject의 OnEnable·OnValidate·Awake는 그 에셋을 불러오는 순간 에디터에서도 실행됩니다."),
            new Rule("auto.executealways", I, Category.AutoRun, @"\[\s*(ExecuteInEditMode|ExecuteAlways)\b",
                "편집 모드에서도 실행되는 컴포넌트", "씬에 놓인 상태에서 플레이하지 않아도 동작합니다."),

            // 네트워크
            new Rule("net.unitywebrequest", M, Category.Network, @"\bUnityWebRequest\b|\bnew\s+WWW\s*\(",
                "인터넷 통신 (UnityWebRequest)", "외부 서버와 데이터를 주고받습니다. 업데이트 확인용일 수도 있으니 주소를 확인하세요."),
            new Rule("net.httpclient", M, Category.Network, @"\b(HttpClient|WebClient|HttpWebRequest|WebRequest\s*\.\s*Create)\b",
                "인터넷 통신 (.NET HTTP)", "외부 서버와 데이터를 주고받습니다."),
            new Rule("net.besthttp", M, Category.Network, @"\bBestHTTP\b|\bnew\s+HTTPRequest\s*\(|\bHTTPManager\s*\.\s*SendRequest\b",
                "인터넷 통신 (BestHTTP)", "VRChat SDK에 들어 있는 BestHTTP로 외부 서버와 데이터를 주고받습니다."),
            new Rule("net.socket", H, Category.Network, @"\b(TcpClient|TcpListener|UdpClient|Socket|ClientWebSocket|HttpListener)\b",
                "직접 소켓 통신", "일반 HTTP보다 낮은 수준의 통신으로, 원격 조종(백도어)에 쓰일 수 있습니다. OSC 연동 도구는 정상적으로 UDP를 쓰기도 하니, 주소가 127.0.0.1(내 PC)인지 확인하세요."),
            new Rule("net.dns", L, Category.Network, @"\bDns\s*\.\s*(GetHost|Resolve)",
                "DNS 조회", "도메인 주소를 직접 조회합니다."),
            new Rule("net.openurl", I, Category.Network, @"Application\s*\.\s*OpenURL\s*\(",
                "웹 브라우저 열기", "기본 브라우저로 링크를 엽니다."),

            // 프로세스·시스템
            // 별칭(using P = …Process), using static, typeof(Process)로 이름을 감춰도 같은 기능이다.
            new Rule("proc.start", H, Category.Process, @"\bProcess\s*\.\s*Start\s*\(|\bProcessStartInfo\b|new\s+(System\.Diagnostics\.)?Process\s*\("
                    + @"|\busing\s+(static\s+)?(\w+\s*=\s*)?(global\s*::\s*)?System\s*\.\s*Diagnostics\s*\.\s*Process\s*;|\btypeof\s*\(\s*(global\s*::\s*)?(System\s*\.\s*Diagnostics\s*\.\s*)?Process\s*\)",
                "다른 프로그램 실행", "PC에 있는 프로그램(cmd, PowerShell 등)을 실행할 수 있습니다. 아바타·월드 기믹에는 거의 필요 없습니다."),
            new Rule("proc.com", H, Category.Process, @"\bType\s*\.\s*GetTypeFrom(ProgID|CLSID)\s*\(|\bManagementClass\b",
                "COM·WMI로 프로그램 실행", "Process를 쓰지 않고 Windows의 COM·WMI 기능으로 프로그램을 실행하거나 시스템을 조작할 수 있습니다."),
            new Rule("proc.registry", H, Category.Process, @"\bMicrosoft\s*\.\s*Win32\b|\bRegistry(Key)?\s*\.",
                "Windows 레지스트리 접근", "시스템 설정을 읽거나 바꿀 수 있습니다."),
            new Rule("proc.exit", M, Category.Process, @"\b(Environment\s*\.\s*(Exit|FailFast)|EditorApplication\s*\.\s*Exit)\s*\(",
                "에디터 강제 종료", "Unity를 강제로 종료시킬 수 있습니다."),
            new Rule("proc.openapp", M, Category.Process, @"EditorUtility\s*\.\s*OpenWithDefaultApp\s*\(",
                "파일을 연결된 프로그램으로 열기", "파일 종류에 따라 실행 파일이 실행될 수도 있습니다."),
            new Rule("proc.fingerprint", L, Category.Process, @"Environment\s*\.\s*(UserName|MachineName|UserDomainName)\b|SystemInfo\s*\.\s*deviceUniqueIdentifier",
                "PC·사용자 식별 정보 읽기", "PC 이름, 사용자 이름, 기기 고유 ID를 읽습니다."),
            new Rule("proc.packagemanager", M, Category.Process, @"\bClient\s*\.\s*(Add|Remove|Embed|AddAndRemove)\s*\(",
                "다른 패키지 설치·제거", "Unity 패키지 매니저로 패키지를 마음대로 추가하거나 지울 수 있습니다."),
            new Rule("proc.defines", L, Category.Process, @"PlayerSettings\s*\.\s*SetScriptingDefineSymbols",
                "컴파일 설정 변경", "스크립팅 정의 기호를 바꿔 다른 코드의 동작을 바꿀 수 있습니다."),
            new Rule("proc.importpkg", M, Category.Process, @"AssetDatabase\s*\.\s*ImportPackage\s*\(",
                "다른 .unitypackage 가져오기", "코드에서 다른 패키지를 가져옵니다. 가져오기 창을 띄우지 않으면 무엇이 들어오는지 볼 수 없습니다."),

            // 네이티브
            new Rule("native.dllimport", H, Category.Native, @"\[\s*(System\.Runtime\.InteropServices\.)?DllImport\b|\bstatic\s+extern\b|\bextern\s+static\b",
                "Windows API 직접 호출 (P/Invoke)", "C#의 안전장치를 벗어나 OS 기능을 직접 부릅니다."),
            new Rule("native.marshal", M, Category.Native, @"Marshal\s*\.\s*(GetDelegateForFunctionPointer|Copy|AllocHGlobal|WriteByte|WriteInt|PtrToStructure)\b",
                "메모리 직접 조작", "Marshal로 메모리를 직접 다룹니다."),
            new Rule("native.fnptr", H, Category.Native, @"\bdelegate\s*\*\s*unmanaged\b|Marshal\s*\.\s*(GetDelegateForFunctionPointer|GetFunctionPointerForDelegate)\b",
                "함수 포인터로 네이티브 코드 실행", "메모리 주소를 함수로 바꿔 실행합니다. 어떤 코드가 실행될지 정적 분석으로는 알 수 없습니다."),
            new Rule("native.unsafe", L, Category.Native, @"\bunsafe\s*[\{\w]",
                "unsafe 코드", "포인터를 쓰는 코드입니다. 성능용인 경우가 많습니다."),

            // 동적 코드
            // Assembly.Load("이름")은 이미 로드된 어셈블리를 이름으로 찾는 것이라 위험하지 않다(lilToon 등).
            // 바이트 배열·파일 경로로 불러오는 경우만 높게 본다. (코드 버전에서 문자열 안쪽은 공백으로 지워져 있다)
            // 괄호 없이 쓴 Assembly.Load(메서드 그룹: Func<byte[], Assembly> l = Assembly.Load)도 같은 기능이다.
            new Rule("dyn.asmload", H, Category.DynamicCode, @"\bAssembly\s*\.\s*(LoadFrom|LoadFile|UnsafeLoadFrom)\s*\(|\bAssembly\s*\.\s*Load\s*\((?!\s*""[^""]*""\s*\))|AppDomain\s*\.\s*CurrentDomain\s*\.\s*Load\s*\((?!\s*""[^""]*""\s*\))"
                    + @"|\bAssembly\s*\.\s*(Load|LoadFrom|LoadFile|UnsafeLoadFrom)\b(?!\s*[\(\w])"
                    + @"|\busing\s+(static\s+)?(\w+\s*=\s*)?(global\s*::\s*)?System\s*\.\s*Reflection\s*\.\s*Assembly\s*;",
                "숨겨진 코드 불러와 실행", "패키지 목록에 보이지 않는 DLL을 메모리나 다른 경로에서 불러올 수 있습니다. 악성 코드에서 자주 쓰는 방식입니다."),
            new Rule("dyn.asmname", L, Category.DynamicCode, @"\bAssembly\s*\.\s*Load\s*\(\s*""[^""]*""\s*\)",
                "이름으로 어셈블리 찾기", "이미 로드된 어셈블리를 이름으로 찾습니다. 다른 도구와 연동할 때 흔히 씁니다."),
            new Rule("dyn.emit", H, Category.DynamicCode, @"System\s*\.\s*Reflection\s*\.\s*Emit|\bILGenerator\b|\bDynamicMethod\b|\bAssemblyBuilder\b",
                "실행 중 코드 생성", "실행하면서 새 코드를 만들어 냅니다."),
            new Rule("dyn.compile", H, Category.DynamicCode, @"\b(CSharpCodeProvider|CodeDomProvider|CompileAssemblyFrom\w+|Microsoft\s*\.\s*CodeAnalysis)\b",
                "실행 중 컴파일", "문자열로 된 소스 코드를 그 자리에서 컴파일해 실행할 수 있습니다."),
            new Rule("dyn.gettype", L, Category.DynamicCode, @"\bType\s*\.\s*GetType\s*\(|\bActivator\s*\.\s*CreateInstance\s*\(",
                "이름으로 타입 찾기", "문자열로 클래스를 찾아 씁니다. 검사를 피하는 데 쓰일 수도 있습니다."),
            new Rule("dyn.reflection", L, Category.DynamicCode, @"\.\s*GetMethod\s*\(|\.\s*InvokeMember\s*\(|BindingFlags\s*\.\s*NonPublic",
                "리플렉션 사용", "에디터 확장에서 흔하지만, 숨은 기능을 부르는 데도 쓰입니다."),
            new Rule("dyn.asmresolve", M, Category.DynamicCode, @"\bAssemblyResolve\s*\+=|\bAssemblyLoad\s*\+=",
                "어셈블리 불러오기 가로채기", "다른 코드가 DLL을 찾을 때 끼어들어 원하는 DLL을 대신 넘겨줄 수 있습니다."),
            new Rule("dyn.harmony", M, Category.DynamicCode, @"\bHarmonyLib\b|\bnew\s+Harmony\s*\(|\[\s*HarmonyPatch",
                "다른 코드를 실행 중에 바꿈 (Harmony)", "Unity나 SDK의 동작을 실행 중에 바꿉니다. 일부 정상 도구도 씁니다."),

            // 파일
            new Rule("fs.specialfolder", M, Category.FileSystem, @"Environment\s*\.\s*(GetFolderPath|SpecialFolder)\b|Application\s*\.\s*(persistentDataPath|temporaryCachePath)\b.*\.\.",
                "프로젝트 밖 사용자 폴더 접근", "AppData, 문서, 바탕화면 같은 개인 폴더 위치를 알아냅니다."),
            new Rule("fs.startup", H, Category.Process, @"SpecialFolder\s*\.\s*(Startup|CommonStartup)\b",
                "Windows 시작 프로그램 폴더", "여기에 파일을 넣으면 PC가 켜질 때마다 실행됩니다. 악성 코드가 PC에 남는 대표적인 방법입니다."),
            new Rule("fs.envvar", L, Category.FileSystem, @"Environment\s*\.\s*(GetEnvironmentVariable|ExpandEnvironmentVariables)\b",
                "환경 변수 읽기", "PATH 같은 시스템 환경 변수를 읽습니다. 프로그램 위치를 찾을 때 흔히 씁니다."),
            new Rule("fs.delete", L, Category.FileSystem, @"\b(File\s*\.\s*Delete|FileUtil\s*\.\s*DeleteFileOrDirectory)\s*\(",
                "파일 삭제", "파일을 지웁니다."),
            new Rule("fs.deletedir", M, Category.FileSystem, @"\bDirectory\s*\.\s*Delete\s*\(",
                "폴더 통째로 삭제", "폴더와 그 안의 내용을 지웁니다."),
            new Rule("fs.write", L, Category.FileSystem, @"\bFile\s*\.\s*(WriteAll\w+|AppendAll\w+|Copy|Move|Replace|Encrypt|SetAttributes|Create|CreateText|AppendText|OpenWrite)\s*\(|\bnew\s+(System\s*\.\s*IO\s*\.\s*)?(FileStream|StreamWriter|BinaryWriter)\s*\(",
                "파일 쓰기·이동", "파일을 만들거나 덮어씁니다."),

            // 난독화
            new Rule("obf.base64", L, Category.Obfuscation, @"Convert\s*\.\s*FromBase64String\s*\(",
                "Base64 해독", "글자로 감춘 데이터를 원래대로 풉니다."),
            new Rule("obf.bytestring", M, Category.Obfuscation, @"Encoding\s*\.\s*\w+\s*\.\s*GetString\s*\(\s*new\s+byte\s*\[\s*\]",
                "숫자 배열로 숨긴 문자열", "문자열을 숫자로 바꿔 숨겨 두었다가 풉니다."),
            // 압축·암호 해독 자체는 흔하다. 코드를 불러오는 기능과 함께 있으면 combo.hidden이 된다.
            new Rule("obf.decompress", L, Category.Obfuscation, @"\b(GZipStream|DeflateStream|BrotliStream|ZLibStream)\b",
                "압축 풀기", "압축된 데이터를 풉니다. 숨긴 코드를 풀 때도 쓰입니다."),
            new Rule("obf.decrypt", L, Category.Obfuscation, @"\bCreateDecryptor\s*\(|\b(RijndaelManaged|TripleDES|DESCryptoServiceProvider|RC2CryptoServiceProvider)\b|\bAes\s*\.\s*Create\s*\(",
                "암호 해독", "암호화된 데이터를 풉니다. 숨긴 코드를 풀 때도 쓰입니다."),
            new Rule("obf.chararith", M, Category.Obfuscation, @"(\(char\)\s*\(?\s*\w+\s*\^)|(\^\s*0x[0-9a-fA-F]+\s*\)\s*;.*char)",
                "XOR로 숨긴 문자열", "글자를 XOR 연산으로 감췄다가 풉니다."),

            // 자격 증명
            // 쓰기(= 값)는 '복사' 버튼에서 흔하다. 읽기만 잡는다.
            new Rule("cred.clipboard", L, Category.Credential, @"\bsystemCopyBuffer\b(?!\s*=[^=])|\bClipboard\s*\.\s*(GetText|GetData|GetDataObject)\s*\(",
                "클립보드 읽기", "복사해 둔 내용을 읽습니다. 붙여넣기 기능에서 흔하지만, 복사한 비밀번호·주소를 가로채는 데도 쓰입니다."),
            new Rule("cred.dpapi", H, Category.Credential, @"\bProtectedData\s*\.\s*Unprotect\b",
                "Windows 보호 데이터 해독 (DPAPI)", "브라우저 저장 비밀번호·쿠키를 풀 때 쓰는 기능입니다."),
        };

        /// <summary>문자열 상수(C# 문자열, DLL 사용자 문자열)에 적용.</summary>
        public static readonly Rule[] Strings =
        {
            new Rule("str.webhook", H, Category.Credential, @"(?i)discord(app)?\.com/api/(v\d+/)?webhooks/|api\.telegram\.org/bot|hooks\.slack\.com/|webhook\.site\b|\.m\.pipedream\.net|requestbin\.",
                "디스코드·텔레그램 웹훅 주소", "정보를 몰래 보내는 데 가장 흔히 쓰이는 통로입니다."),
            // Base64·16진수로 적은 실행 파일 머리말("MZ"…). 코드 속에 DLL·EXE를 통째로 숨긴 것이다.
            new Rule("str.embeddedpe", H, Category.Obfuscation, @"TVqQAAMAAAAEAAAA|\bTV(qQ|pQ|oA)AA[A-Za-z0-9+/]{60,}|(?i)\b4d5a90000300000004000000",
                "문자열로 숨긴 실행 파일", "Base64·16진수로 적은 DLL·EXE가 들어 있습니다. 풀어서 불러오면 검사하지 못한 코드가 실행됩니다."),
            new Rule("str.comobj", H, Category.Process, @"(?i)\b(Shell\.Application|WScript\.Shell|Schedule\.Service|MMC20\.Application|ShellBrowserWindow|ShellWindows|Win32_Process|Win32_ScheduledJob)\b",
                "프로그램을 실행하는 COM·WMI 이름", "Process 없이 다른 프로그램을 실행하거나 예약 작업을 만들 때 쓰는 Windows 기능 이름입니다."),
            new Rule("str.apiname", M, Category.DynamicCode, @"^(System\.Diagnostics\.Process(StartInfo)?|Microsoft\.Win32\.Registry(Key)?|System\.Reflection\.Assembly|System\.Runtime\.InteropServices\.Marshal|System\.Net\.(WebClient|Http\.HttpClient|Sockets\.\w+))(\s*,.*)?$|^(LoadFrom|LoadFile|UnsafeLoadFrom|GetDelegateForFunctionPointer)$",
                "위험한 기능의 이름을 문자열로 씀", "프로그램 실행·코드 불러오기 같은 기능을 이름으로 찾아 부를 때 쓰는 문자열입니다. 리플렉션과 함께 쓰면 검사를 피할 수 있습니다."),
            new Rule("str.unitysupply", M, Category.Process, @"(?i)\bscopedRegistries\b|Packages[\\/]+(manifest|packages-lock)\.json|\b(csc|mcs)\.rsp\b",
                "Unity 패키지·컴파일 설정 파일", "패키지 목록(manifest.json)이나 컴파일러 설정(csc.rsp)을 가리킵니다. 고치면 다른 패키지를 몰래 들이거나 컴파일을 바꿀 수 있습니다."),
            new Rule("str.regsystem", H, Category.Process, @"(?i)CurrentVersion\\+(Run(Once|Services|OnceEx)?|Policies|Winlogon)\b|Image File Execution Options|Windows Defender\\+Exclusions|\\+Policies\\+|AppInit_DLLs|shell\\+open\\+command|Active Setup\\+Installed Components|UserInitMprLogonScript",
                "PC 시작·보안 설정 레지스트리 키", "Windows가 켜질 때 프로그램을 실행시키거나, 백신 예외·보안 정책을 바꾸는 데 쓰는 레지스트리 키 이름이 들어 있습니다. 라이선스 확인 같은 일반적인 용도에는 필요 없는 키입니다."),
            new Rule("str.startup", H, Category.Process, @"(?i)Start Menu\\+Programs\\+Startup|Start Menu/Programs/Startup|shell:startup",
                "Windows 시작 프로그램 폴더 경로", "여기에 파일을 넣으면 PC가 켜질 때마다 실행됩니다. 악성 코드가 PC에 남는 대표적인 방법입니다."),
            new Rule("str.shell", H, Category.Process, @"(?i)(\bcmd\.exe|\bcmd\s*/[ck]\b|\bpowershell|\bpwsh\b|\bwscript|\bcscript|\bmshta\b|\brundll32|\bregsvr32|\bcertutil|\bbitsadmin|\bschtasks|/bin/(ba)?sh\b"
                    + @"|\bmsiexec|\bmsbuild\.exe|\binstallutil|\bregasm|\bregsvcs|\bwmic\b|\bcurl\.exe|Add-MpPreference|\bExclusionPath\b)",
                "명령 프롬프트·스크립트 실행기 이름", "cmd, PowerShell 등 다른 명령을 실행하는 도구 이름이 들어 있습니다."),
            new Rule("str.browserdata", H, Category.Credential, @"(?i)(Login Data|Local State|Web Data|\\Cookies\b|/Cookies\b|leveldb|Local Storage|wallet\.dat|Exodus|MetaMask|nkbihfbeogaeaoehlefnkodbefgpgknn|Telegram Desktop|\btdata\b|discordcanary|discordptb|logins\.json|key4\.db|cookies\.sqlite|encrypted_key|loginusers\.vdf|\bssfn|ROBLOSECURITY)",
                "브라우저·메신저 저장소 경로", "브라우저 비밀번호, 디스코드 토큰, 지갑 등을 훔치는 코드에 흔히 보이는 경로입니다."),
            new Rule("str.vrcauth", H, Category.Credential, @"(?i)\b(authcookie|auth_cookie|twoFactorAuth|ApiCredentials)\b",
                "VRChat 로그인 정보 관련 단어", "VRChat 계정 인증 정보에 접근할 수 있습니다. SDK가 아닌 패키지에 있다면 의심하세요."),
            new Rule("str.appdata", M, Category.FileSystem, @"(?i)%(APPDATA|LOCALAPPDATA|USERPROFILE|TEMP)%|\\AppData\\|/AppData/|LocalLow[\\/]VRChat",
                "개인 폴더 경로", "프로젝트 밖의 사용자 폴더를 가리킵니다."),
            new Rule("str.githubraw", L, Category.Network, @"(?i)(raw\.githubusercontent\.com|gist\.githubusercontent\.com)",
                "GitHub 원본 파일 주소", "버전 확인용 파일을 받을 때 흔히 쓰지만, 코드를 내려받는 데도 쓰입니다."),
            new Rule("str.paste", H, Category.Network, @"(?i)(pastebin\.com|paste\.ee|hastebin|transfer\.sh|ngrok(-free)?\.(io|app)|(cdn|media)\.discordapp\.(com|net)/attachments|file\.io|anonfiles|mega\.nz|bit\.ly|tinyurl\.com"
                    + @"|gofile\.io|catbox\.moe|pixeldrain\.com|\b0x0\.st\b|trycloudflare\.com|rentry\.(co|org)|\bis\.gd/|cutt\.ly)",
                "파일·코드 내려받기에 자주 쓰이는 주소", "외부에서 추가 코드를 받아오는 데 흔히 쓰이는 주소입니다."),
            // 정상 도구도 쓰는 곳이라 보조 신호로만 둔다.
            new Rule("str.filehost", L, Category.Network, @"(?i)(\.workers\.dev\b|drive\.google\.com/uc\b|dropbox\.com/\S*[?&]dl=1|dl\.dropboxusercontent\.com)",
                "파일을 바로 내려받는 주소", "Google Drive·Dropbox·Cloudflare Workers처럼 파일을 바로 내려받게 하는 주소입니다. 무엇을 받는지 확인하세요."),
            new Rule("str.ipurl", H, Category.Network, @"(?i)\b(https?|tcp|udp|wss?)://(?!(127|10|0)\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|169\.254\.)\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}",
                "IP 주소로 된 접속 주소", "도메인 없이 인터넷의 IP로 직접 접속합니다. 원격 조종 서버에서 흔한 방식입니다."),
            new Rule("str.localurl", L, Category.Network, @"(?i)\b(https?|tcp|udp|wss?)://((127|10|0)\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|169\.254\.)\d{1,3}\.\d{1,3}(\.\d{1,3})?|\blocalhost:\d+",
                "내 PC·공유기 안의 주소", "127.0.0.1이나 192.168.x.x처럼 같은 PC·집 안 네트워크를 가리킵니다. OSC·로컬 서버 연동에서 흔합니다."),
            new Rule("str.exefile", L, Category.Executable, @"(?i)\.(exe|bat|cmd|ps1|vbs|scr|hta|msi)\b(?!\w)",
                "실행 파일 이름", "실행 파일을 가리키는 문자열이 있습니다."),
            new Rule("str.url", I, Category.Network, @"(?i)\b(https?|wss?)://[^\s""'<>]+",
                "외부 주소", null),
        };

        /// <summary>DLL이 참조하는 .NET API (네임스페이스.타입 또는 네임스페이스.타입::멤버)에 적용.</summary>
        public static readonly Rule[] Api =
        {
            new Rule("api.process", H, Category.Process, @"^System\.Diagnostics\.(Process|ProcessStartInfo)(::|$)",
                "다른 프로그램 실행", "DLL 안에서 System.Diagnostics.Process를 씁니다."),
            new Rule("api.registry", H, Category.Process, @"^Microsoft\.Win32\.Registry",
                "Windows 레지스트리 접근", "DLL 안에서 레지스트리를 다룹니다."),
            new Rule("api.asmload", H, Category.DynamicCode, @"^System\.(Reflection\.Assembly|AppDomain)::((LoadFrom|LoadFile|UnsafeLoadFrom)(\(.*\))?|Load(\((?!(string|System\.Reflection\.AssemblyName)\)).*\))?)$",
                "숨겨진 코드 불러와 실행", "DLL이 또 다른 코드를 메모리에서 불러옵니다."),
            new Rule("api.emit", H, Category.DynamicCode, @"^System\.Reflection\.Emit\.",
                "실행 중 코드 생성", "System.Reflection.Emit을 씁니다."),
            new Rule("api.compile", H, Category.DynamicCode, @"^(Microsoft\.CSharp\.CSharpCodeProvider|System\.CodeDom\.Compiler\.|Microsoft\.CodeAnalysis\.)",
                "실행 중 컴파일", "소스 코드를 그 자리에서 컴파일합니다."),
            new Rule("api.dpapi", H, Category.Credential, @"^System\.Security\.Cryptography\.ProtectedData",
                "Windows 보호 데이터 해독 (DPAPI)", "브라우저 저장 비밀번호·쿠키를 풀 때 쓰는 기능입니다."),
            new Rule("api.marshalfp", H, Category.Native, @"^System\.Runtime\.InteropServices\.Marshal::GetDelegateForFunctionPointer$",
                "함수 포인터로 네이티브 코드 실행", "메모리 주소를 함수로 바꿔 실행합니다."),
            new Rule("api.http", M, Category.Network, @"^(System\.Net\.(WebClient|HttpWebRequest|WebRequest|Http\.HttpClient|HttpListener)|UnityEngine\.Networking\.UnityWebRequest|UnityEngine\.WWW)(::|$)",
                "인터넷 통신", "DLL이 외부 서버와 통신합니다."),
            new Rule("api.besthttp", M, Category.Network, @"^BestHTTP\.(?!SecureProtocol\.)",
                "인터넷 통신 (BestHTTP)", "DLL이 VRChat SDK의 BestHTTP로 외부 서버와 통신합니다."),
            new Rule("api.socket", H, Category.Network, @"^System\.Net\.(Sockets\.|WebSockets\.)",
                "직접 소켓 통신", "DLL이 소켓으로 통신합니다. 원격 조종(백도어)에 쓰일 수 있습니다. OSC 연동 도구는 정상적으로 UDP를 쓰기도 합니다."),
            new Rule("api.specialfolder", M, Category.FileSystem, @"^System\.Environment::GetFolderPath$",
                "사용자 폴더 위치 조회", "AppData 같은 개인 폴더 위치를 알아냅니다."),
            new Rule("api.asmname", L, Category.DynamicCode, @"^System\.(Reflection\.Assembly|AppDomain)::Load\((string|System\.Reflection\.AssemblyName)\)$",
                "이름으로 어셈블리 찾기", "이미 로드된 어셈블리를 이름으로 찾습니다."),
            new Rule("api.envvar", L, Category.FileSystem, @"^System\.Environment::(GetEnvironmentVariable|ExpandEnvironmentVariables)$",
                "환경 변수 읽기", null),
            new Rule("api.deletedir", M, Category.FileSystem, @"^System\.IO\.Directory::Delete$",
                "폴더 통째로 삭제", null),
            new Rule("api.fswrite", L, Category.FileSystem, @"^System\.IO\.File::(Delete|WriteAll\w+|Copy|Move|Replace)$",
                "파일 쓰기·삭제", null),
            new Rule("api.exit", M, Category.Process, @"^(System\.Environment::(Exit|FailFast)|UnityEditor\.EditorApplication::Exit)$",
                "에디터 강제 종료", null),
            new Rule("api.fingerprint", L, Category.Process, @"^System\.Environment::get_(UserName|MachineName|UserDomainName)$",
                "PC·사용자 식별 정보 읽기", null),
            new Rule("api.autorun", L, Category.AutoRun, @"^UnityEditor\.(InitializeOnLoadAttribute|InitializeOnLoadMethodAttribute|Callbacks\.DidReloadScripts|AssetPostprocessor"
                    + @"|AssetImporters\.ScriptedImporter(Attribute)?|AssetModificationProcessor|Callbacks\.(OnOpenAsset|PostProcessBuild|PostProcessScene)(Attribute)?|InitializeOnEnterPlayModeAttribute"
                    + @"|Build\.(IPreprocessBuildWithReport|IPostprocessBuildWithReport|IProcessSceneWithReport|IPreprocessBuild|IPostprocessBuild|IProcessScene|IPreprocessShaders))$"
                    + @"|^UnityEngine\.RuntimeInitializeOnLoadMethodAttribute$|^VRC\.SDKBase\.Editor\.BuildPipeline\.IVRCSDK\w*Callback$",
                "에디터가 켜질 때 자동 실행", "DLL 안에 자동 실행 표시가 있습니다."),
            new Rule("api.harmony", M, Category.DynamicCode, @"^HarmonyLib\.",
                "다른 코드를 실행 중에 바꿈 (Harmony)", null),
            new Rule("api.base64", L, Category.Obfuscation, @"^System\.Convert::FromBase64String$",
                "Base64 해독", null),
            new Rule("api.pkgman", M, Category.Process, @"^UnityEditor\.PackageManager\.Client::(Add|Remove|Embed|AddAndRemove)$",
                "다른 패키지 설치·제거", null),
            // 스크립트 규칙(Code)과 짝을 맞춘 것. CodeToApi 표 참고.
            new Rule("api.com", H, Category.Process, @"^System\.Type::GetTypeFrom(ProgID|CLSID)$|^System\.Management\.ManagementClass(::|$)",
                "COM·WMI로 프로그램 실행", "DLL이 Process 없이 Windows의 COM·WMI 기능으로 프로그램을 실행하거나 시스템을 조작할 수 있습니다."),
            new Rule("api.reflection", L, Category.DynamicCode, @"^System\.Reflection\.(MethodBase|MethodInfo|ConstructorInfo|PropertyInfo|FieldInfo)::(Invoke|GetValue|SetValue)$|^System\.Type::(InvokeMember|GetMethod)$",
                "리플렉션 사용", "에디터 확장에서 흔하지만, 숨은 기능을 부르는 데도 쓰입니다."),
            new Rule("api.gettype", L, Category.DynamicCode, @"^System\.Type::GetType$|^System\.Reflection\.Assembly::GetType$|^System\.Activator::CreateInstance$",
                "이름으로 타입 찾기", "문자열로 클래스를 찾아 씁니다. 검사를 피하는 데 쓰일 수도 있습니다."),
            new Rule("api.editorupdate", L, Category.AutoRun, @"^UnityEditor\.EditorApplication::(add_)?(update|delayCall|projectChanged|hierarchyChanged)$",
                "에디터 이벤트에 상주", "EditorApplication 이벤트에 등록해 계속 실행됩니다."),
            new Rule("api.executealways", I, Category.AutoRun, @"^UnityEngine\.(ExecuteAlways|ExecuteInEditMode)$",
                "편집 모드에서도 실행되는 컴포넌트", null),
            new Rule("api.clipboard", L, Category.Credential, @"^UnityEngine\.GUIUtility::get_systemCopyBuffer$|^UnityEditor\.EditorGUIUtility::get_systemCopyBuffer$|^System\.Windows\.Forms\.Clipboard::(GetText|GetData|GetDataObject)$",
                "클립보드 읽기", null),
            new Rule("api.dns", L, Category.Network, @"^System\.Net\.Dns(::|$)",
                "DNS 조회", null),
            new Rule("api.openurl", I, Category.Network, @"^UnityEngine\.Application::OpenURL$",
                "웹 브라우저 열기", null),
            new Rule("api.openapp", M, Category.Process, @"^UnityEditor\.EditorUtility::OpenWithDefaultApp$",
                "파일을 연결된 프로그램으로 열기", "파일 종류에 따라 실행 파일이 실행될 수도 있습니다."),
            new Rule("api.defines", L, Category.Process, @"^UnityEditor\.PlayerSettings::SetScriptingDefineSymbols",
                "컴파일 설정 변경", null),
            new Rule("api.importpkg", M, Category.Process, @"^UnityEditor\.AssetDatabase::ImportPackage$",
                "다른 .unitypackage 가져오기", null),
            new Rule("api.marshal", M, Category.Native, @"^System\.Runtime\.InteropServices\.Marshal::(Copy|AllocHGlobal|WriteByte|WriteInt\d*|WriteIntPtr|PtrToStructure|GetFunctionPointerForDelegate)$",
                "메모리 직접 조작", null),
            new Rule("api.asmresolve", M, Category.DynamicCode, @"^System\.AppDomain::add_(AssemblyResolve|AssemblyLoad)$",
                "어셈블리 불러오기 가로채기", null),
            new Rule("api.decompress", L, Category.Obfuscation, @"^System\.IO\.Compression\.(GZipStream|DeflateStream|BrotliStream|ZLibStream)(::|$)",
                "압축 풀기", null),
            new Rule("api.decrypt", L, Category.Obfuscation, @"^System\.Security\.Cryptography\.(\w+::CreateDecryptor$|(RijndaelManaged|TripleDES|DESCryptoServiceProvider|RC2CryptoServiceProvider)(::|$)|Aes::Create$)",
                "암호 해독", null),
            new Rule("api.fswrite2", L, Category.FileSystem, @"^System\.IO\.File::(Create|CreateText|AppendText|OpenWrite|AppendAll\w+|Encrypt|SetAttributes)$|^System\.IO\.(FileStream|StreamWriter|BinaryWriter)::\.ctor$",
                "파일 쓰기·이동", null),
        };

        /// <summary>
        /// 스크립트 규칙(Code)마다 DLL 쪽(Api 등) 짝. 스크립트에서는 잡히는데 DLL로 바꾸면 안 잡히는 일이 없도록
        /// 테스트(haetae rule-pairs)가 모든 Code 규칙이 여기 있는지, 짝 규칙이 실제로 있는지 확인한다.
        /// null은 IL에서 같은 형태로 찾을 수 없어 일부러 짝이 없는 것(이유를 함께 적는다).
        /// </summary>
        public static readonly Dictionary<string, string> CodeToApi = new Dictionary<string, string>
        {
            { "auto.initonload", "api.autorun" }, { "auto.initonloadmethod", "api.autorun" }, { "auto.didreload", "api.autorun" },
            { "auto.postprocessor", "api.autorun" }, { "auto.editorupdate", "api.editorupdate" }, { "auto.executealways", "api.executealways" },
            { "auto.importer", "api.autorun" }, { "auto.modproc", "api.autorun" }, { "auto.build", "api.autorun" },
            { "auto.openasset", "api.autorun" }, { "auto.playmode", "api.autorun" },
            { "auto.soenable", null },          // ScriptableObject 참조는 어디에나 있고, OnEnable은 이름뿐이라 IL 참조로는 구분할 수 없다
            { "cred.clipboard", "api.clipboard" },
            { "net.unitywebrequest", "api.http" }, { "net.httpclient", "api.http" }, { "net.besthttp", "api.besthttp" },
            { "net.socket", "api.socket" }, { "net.dns", "api.dns" }, { "net.openurl", "api.openurl" },
            { "proc.start", "api.process" }, { "proc.com", "api.com" }, { "proc.registry", "api.registry" }, { "proc.exit", "api.exit" },
            { "proc.openapp", "api.openapp" }, { "proc.fingerprint", "api.fingerprint" }, { "proc.packagemanager", "api.pkgman" },
            { "proc.defines", "api.defines" }, { "proc.importpkg", "api.importpkg" },
            { "native.dllimport", "dll.pinvoke" }, { "native.fnptr", "api.marshalfp" }, { "native.marshal", "api.marshal" },
            { "native.unsafe", null },          // 포인터 코드는 IL 명령으로만 드러난다 (참조 이름이 없음)
            { "dyn.asmload", "api.asmload" }, { "dyn.asmname", "api.asmname" }, { "dyn.emit", "api.emit" }, { "dyn.compile", "api.compile" },
            { "dyn.gettype", "api.gettype" }, { "dyn.reflection", "api.reflection" }, { "dyn.asmresolve", "api.asmresolve" },
            { "dyn.harmony", "api.harmony" },
            { "fs.specialfolder", "api.specialfolder" },
            { "fs.startup", null },             // SpecialFolder.Startup은 IL에서 숫자 상수가 된다
            { "fs.envvar", "api.envvar" }, { "fs.delete", "api.fswrite" }, { "fs.deletedir", "api.deletedir" }, { "fs.write", "api.fswrite2" },
            { "obf.base64", "api.base64" }, { "obf.decompress", "api.decompress" }, { "obf.decrypt", "api.decrypt" },
            { "obf.bytestring", null },         // IL에서는 배열 초기화 데이터라 이름으로 찾을 수 없다
            { "obf.chararith", null },          // 같은 이유 (XOR 연산)
            { "cred.dpapi", "api.dpapi" },
        };

        /// <summary>
        /// 네이티브 DLL(혼합 모드 포함)이 import 표로 가져오는 Windows 함수. "모듈!함수"에 맞춘다.
        /// 코드는 볼 수 없지만, 무엇을 부를 수 있는지는 알 수 있다. 네이티브 DLL의 등급(위험)은 그대로고, 이 항목은 더하기만 한다.
        /// VirtualAlloc·LoadLibrary처럼 평범한 라이브러리도 늘 쓰는 함수는 넣지 않는다.
        /// </summary>
        public static readonly List<Rule> NativeImports = new List<Rule>
        {
            new Rule("native.proc", H, Category.Process, @"(?i)!(CreateProcess(AsUser|WithLogon|WithToken)?[AW]|ShellExecute(Ex)?[AW]|WinExec)$",
                "다른 프로그램 실행", "네이티브 DLL이 프로그램을 실행하는 Windows 함수를 가져옵니다."),
            new Rule("native.inject", H, Category.Process, @"(?i)!(VirtualAllocEx|WriteProcessMemory|CreateRemoteThread(Ex)?|NtWriteVirtualMemory|NtCreateThreadEx|RtlCreateUserThread|QueueUserAPC|SetThreadContext)$",
                "다른 프로그램의 메모리 조작", "다른 프로세스에 코드를 써 넣고 실행할 때 쓰는 함수입니다."),
            new Rule("native.download", H, Category.Network, @"(?i)!URLDownloadTo(Cache)?File[AW]$",
                "파일 내려받기", "인터넷에서 파일을 내려받아 저장하는 함수입니다."),
            new Rule("native.net", M, Category.Network, @"(?i)^(wininet|winhttp|urlmon|ws2_32|wsock32)(\.dll)?!",
                "인터넷 통신", "네이티브 DLL이 인터넷 통신 라이브러리의 함수를 가져옵니다."),
            new Rule("native.cred", H, Category.Credential, @"(?i)!(CryptUnprotectData|CredEnumerate[AW]|CredRead[AW]|LsaRetrievePrivateData)$",
                "저장된 비밀번호·토큰 풀기", "브라우저나 Windows에 저장된 로그인 정보를 풀 때 쓰는 함수입니다."),
            new Rule("native.keys", M, Category.Credential, @"(?i)!(SetWindowsHookEx[AW]|GetAsyncKeyState|RegisterRawInputDevices)$",
                "키보드·마우스 입력 가로채기", "단축키 처리에도 쓰지만, 입력 내용을 몰래 기록하는 데도 쓰입니다."),
            new Rule("native.registry", M, Category.Process, @"(?i)!Reg(SetValueEx|SetKeyValue|CreateKeyEx|DeleteKey(Ex)?|DeleteTree|DeleteValue)[AW]$",
                "레지스트리 쓰기·삭제", null),
            new Rule("native.system", H, Category.Process, @"(?i)!(CreateService[AW]|AdjustTokenPrivileges|RtlAdjustPrivilege|NtRaiseHardError)$",
                "서비스 등록·권한 변경", "Windows 서비스를 만들거나 프로세스 권한을 바꾸는 함수입니다."),
            new Rule("native.clipboard", L, Category.Credential, @"(?i)!GetClipboardData$",
                "클립보드 읽기", null),
        };

        /// <summary>네이티브 함수 이름 중 특히 위험한 것.</summary>
        public static readonly HashSet<string> DangerousImports = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase)
        {
            "CreateProcessA", "CreateProcessW", "ShellExecuteA", "ShellExecuteW", "ShellExecuteExW", "WinExec",
            "VirtualAlloc", "VirtualAllocEx", "VirtualProtect", "WriteProcessMemory", "CreateRemoteThread",
            "LoadLibraryA", "LoadLibraryW", "GetProcAddress", "URLDownloadToFileA", "URLDownloadToFileW",
            "InternetOpenA", "InternetOpenW", "InternetReadFile", "CryptUnprotectData", "SetWindowsHookExA", "SetWindowsHookExW",
            "GetAsyncKeyState", "NtCreateThreadEx", "RtlAdjustPrivilege", "NtRaiseHardError",
            "ShellExecuteExA", "CreateProcessAsUserA", "CreateProcessAsUserW", "LoadLibraryExA", "LoadLibraryExW", "OpenProcess",
            "ReadProcessMemory", "NtAllocateVirtualMemory", "NtWriteVirtualMemory", "QueueUserAPC", "SetThreadContext",
            "InternetOpenUrlA", "InternetOpenUrlW", "WinHttpOpen", "URLDownloadToCacheFileA", "URLDownloadToCacheFileW",
            "RegSetValueExA", "RegSetValueExW", "CreateServiceA", "CreateServiceW", "AdjustTokenPrivileges", "MiniDumpWriteDump",
            "GetClipboardData", "SetClipboardData",
        };

        public static readonly HashSet<string> ExecutableExtensions = new HashSet<string>
        {
            ".exe", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".jse", ".wsf", ".wsh", ".hta", ".scr", ".com",
            ".msi", ".lnk", ".reg", ".sh", ".command", ".jar", ".py", ".pyw", ".cpl", ".pif", ".url", ".appref-ms",
        };

        public static readonly HashSet<string> NativeExtensions = new HashSet<string> { ".so", ".dylib", ".bundle", ".a", ".lib", ".sys", ".ocx", ".drv" };

        public static readonly string[] ObfuscatorMarks =
        {
            "ConfusedByAttribute", "ConfuserEx", "DotfuscatorAttribute", "SmartAssembly", "Obfuscar", "ObfuscatedByGoliath",
            "BabelObfuscatorAttribute", "Eazfuscator", "CryptoObfuscator", "Agile.NET", "dnGuard", "Xenocode",
            "ArmDot", "KoiVM", "NETGuard",
        };
    }
}
