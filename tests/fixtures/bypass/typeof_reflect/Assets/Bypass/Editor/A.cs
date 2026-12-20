using System.Diagnostics;
class A
{
    static void F() { typeof(Process).GetMethod("Start", new[] { typeof(string) }).Invoke(null, new object[] { "notepad" }); }
}