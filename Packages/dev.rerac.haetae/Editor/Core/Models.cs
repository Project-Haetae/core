using System;
using System.Collections.Generic;

namespace Haetae
{
    public enum Severity { Info = 0, Low = 1, Medium = 2, High = 3 }

    public enum Category
    {
        AutoRun,      // 가져오자마자 / 에디터가 켜질 때 스스로 실행
        Network,      // 인터넷 통신
        Process,      // 다른 프로그램 실행, 레지스트리, 종료
        Native,       // 네이티브 코드 (P/Invoke, 네이티브 DLL)
        DynamicCode,  // 리플렉션, 런타임 코드 로드/생성
        FileSystem,   // 프로젝트 밖 파일 접근, 삭제
        Obfuscation,  // 난독화, 숨겨진 데이터
        Credential,   // 토큰, 쿠키, 브라우저 정보
        Overwrite,    // 기존 에셋, SDK, 설정 덮어쓰기
        Executable,   // 실행 파일, 위장 파일
        Other,
    }

    public enum ItemKind { Folder, Script, ManagedDll, NativeBinary, Executable, AssemblyDef, CompilerConfig, NestedPackage, Asset }

    public sealed class Finding
    {
        public string RuleId;
        public Severity Severity;
        public Category Category;
        public string Title;
        public string Detail;
        public int Line;            // 1부터, 0이면 줄 정보 없음
        public string Snippet;
        public List<int> MoreLines = new List<int>();

        public override string ToString()
        {
            var where = Line > 0 ? " (line " + Line + (MoreLines.Count > 0 ? " +" + MoreLines.Count : "") + ")" : "";
            return "[" + Severity + "/" + Category + "] " + Title + where + (string.IsNullOrEmpty(Detail) ? "" : " - " + Detail);
        }
    }

    public sealed class PackageItem
    {
        public string Guid;
        public string Path;
        public long Size;
        public bool HasAsset;
        public bool HasMeta;
        public byte[] Content;       // 분석에 쓰인 내용 (일부만 담길 수 있음)
        public bool ContentComplete;
        public string Meta;
        public ItemKind Kind;
        public bool RunsInEditor;
        public readonly List<Finding> Findings = new List<Finding>();

        public string Extension
        {
            get
            {
                // Windows는 이름 끝의 점·공백을 버린다: 'A.cs.'도 'A.cs'로 만들어져 스크립트로 컴파일된다.
                var name = FileName.TrimEnd('.', ' ');
                int dot = name.LastIndexOf('.');
                return dot < 0 ? "" : name.Substring(dot).ToLowerInvariant();
            }
        }

        public string FileName
        {
            get
            {
                var p = Path ?? "";
                int slash = p.LastIndexOf('/');
                return slash < 0 ? p : p.Substring(slash + 1);
            }
        }

        public Severity MaxSeverity
        {
            get
            {
                var max = Severity.Info;
                foreach (var f in Findings) if (f.Severity > max) max = f.Severity;
                return max;
            }
        }

        public bool Has(Category c, Severity atLeast = Severity.Info)
        {
            foreach (var f in Findings) if (f.Category == c && f.Severity >= atLeast) return true;
            return false;
        }
    }

    public sealed class ScanReport
    {
        public string PackagePath;
        public string PackageName;
        public readonly List<PackageItem> Items = new List<PackageItem>();
        public readonly List<Finding> PackageFindings = new List<Finding>();
        public double Seconds;
        public long TotalBytes;
        public string Error;
        // VPM(VCC) zip일 때
        public bool IsVpm;
        public string VpmName, VpmVersion, VpmDisplayName;
        public readonly List<KeyValuePair<string, string>> VpmLegacy = new List<KeyValuePair<string, string>>();
        // VCC 저장소 점검일 때 (Items는 저장소 하나에 하나)
        public VccSummary Vcc;
        /// <summary>가져오기(설치)를 이 창에서 하지 않는 결과: VPM zip, 저장소 점검.</summary>
        public bool NoImport { get { return IsVpm || Vcc != null; } }

        public Severity Overall
        {
            get
            {
                var max = Severity.Info;
                foreach (var f in PackageFindings) if (f.Severity > max) max = f.Severity;
                foreach (var i in Items) { var s = i.MaxSeverity; if (s > max) max = s; }
                return max;
            }
        }

        public int CountItems(Severity s)
        {
            int n = 0;
            foreach (var i in Items) if (i.MaxSeverity == s) n++;
            return n;
        }

        public int CountKind(ItemKind k)
        {
            int n = 0;
            foreach (var i in Items) if (i.Kind == k) n++;
            return n;
        }

        public int CountCategory(Category c, Severity atLeast)
        {
            int n = 0;
            foreach (var i in Items) foreach (var f in i.Findings) if (f.Category == c && f.Severity >= atLeast) n++;
            foreach (var f in PackageFindings) if (f.Category == c && f.Severity >= atLeast) n++;
            return n;
        }
    }

    /// <summary>현재 열린 Unity 프로젝트 정보. CLI에서는 null.</summary>
    public interface IProjectContext
    {
        /// <summary>프로젝트에 이미 있는 GUID면 그 경로, 없으면 null.</summary>
        string PathForGuid(string guid);
        bool FileExists(string projectRelativePath);
    }
}
