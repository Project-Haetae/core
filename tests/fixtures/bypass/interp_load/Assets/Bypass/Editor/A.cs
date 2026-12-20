using System.Reflection;
class A
{
    // code inside {} of an interpolated string is still code
    static string F(byte[] b) { return $"{Assembly.Load(b)}"; }
}