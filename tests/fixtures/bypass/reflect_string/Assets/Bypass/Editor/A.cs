using System;
class A
{
    static void F() { Type.GetType("System.Diagnostics.Process, System").GetMethod("Start", new[] { typeof(string) }).Invoke(null, new object[] { "notepad" }); }
}