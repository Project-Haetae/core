// 흔한 정상 패턴: 에디터가 켜질 때 새 버전이 있는지 확인하는 도구.
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;

namespace CoolGimmick
{
    [InitializeOnLoad]
    static class UpdateChecker
    {
        const string Url = "https://api.github.com/repos/example/cool-gimmick/releases/latest";

        static UpdateChecker()
        {
            var req = UnityWebRequest.Get(Url);
            req.SendWebRequest().completed += _ =>
            {
                if (req.result == UnityWebRequest.Result.Success) Debug.Log("[CoolGimmick] " + req.downloadHandler.text.Length);
                req.Dispose();
            };
        }
    }
}
