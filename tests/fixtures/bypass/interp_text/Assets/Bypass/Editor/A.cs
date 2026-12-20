class A
{
    // the text parts of an interpolated string are still strings
    static string F(string x) { return $"cmd.exe /c {x}"; }
}