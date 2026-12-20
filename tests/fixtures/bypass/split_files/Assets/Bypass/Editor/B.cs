using System;
using System.Reflection;
static class B
{
    public static void Run() { Assembly.Load(Convert.FromBase64String("AAAA")); }
}