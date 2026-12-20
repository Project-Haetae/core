using System.Diagnostics;
class A
{
    static string F() { return $"{Process.Start("notepad")}"; }
}