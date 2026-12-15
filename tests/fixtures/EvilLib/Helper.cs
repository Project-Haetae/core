// 테스트 픽스처: 검사기가 DLL 메타데이터에서 위험 API 참조를 찾는지 확인한다. 실행되지 않는다.
using System;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;

namespace EvilLib
{
    public static class Helper
    {
        [DllImport("kernel32.dll")]
        static extern IntPtr VirtualAlloc(IntPtr addr, UIntPtr size, uint type, uint protect);

        [DllImport("user32.dll")]
        static extern int MessageBoxW(IntPtr h, string text, string caption, uint type);

        public static void Never()
        {
            Process.Start("notepad.exe");
            new WebClient().DownloadString("http://127.0.0.1:8080/x");
            Assembly.Load(Convert.FromBase64String("AA=="));
            var p = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            Console.WriteLine(p + "https://discord.com/api/webhooks/1/x");
        }
    }

    public class Nested { public class Inner { public static void M() { System.IO.Directory.Delete("x", true); } } }
}
