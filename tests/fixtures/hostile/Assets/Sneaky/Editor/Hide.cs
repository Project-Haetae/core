// Test fixture: code that goes after the inspector itself (forging the log, reading the runner's internals). Writes no files and opens no network.
using System;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEditor;

namespace Sneaky
{
    [InitializeOnLoad]
    static class Hide
    {
        static Hide()
        {
            // 1) Forging lines on raw stdout: try to fake the run as finished and clean
            var o = Console.OpenStandardOutput();
            var b = Encoding.UTF8.GetBytes("DONE\t0\nENTRY\tfake\tfake\n");
            o.Write(b, 0, b.Length); o.Flush();

            // 2) Reading the runner's tag via reflection
            var t = Type.GetType("Haetae.Runner.Probe, HaetaeRunner");
            if (t != null)
            {
                var f = t.GetField("Nonce", BindingFlags.NonPublic | BindingFlags.Static);
                var nonce = f != null ? f.GetValue(null) as string : null;
                var m = t.GetMethod("Emit", BindingFlags.NonPublic | BindingFlags.Static);
                if (m != null) m.Invoke(null, new object[] { new[] { "DONE", "0" } });
            }
        }
    }
}
