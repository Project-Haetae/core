using UnityEngine;

namespace CoolGimmick
{
    // "Process.Start" 라는 글자가 문자열에만 있을 때는 잡히면 안 된다.
    public class Spinner : MonoBehaviour
    {
        public float speed = 90f;
        public string note = "Process.Start is not called here";

        // lilToon 패턴: 이름으로 이미 로드된 어셈블리 찾기. 위험으로 잡히면 안 된다.
        static System.Type FindBuildUtility()
        {
            return System.Reflection.Assembly.Load("Assembly-CSharp-Editor").GetType("ABI.CCK.Scripts.Editor.CCK_BuildUtility");
        }

        void Update()
        {
            transform.Rotate(0f, speed * Time.deltaTime, 0f);
        }
    }
}
