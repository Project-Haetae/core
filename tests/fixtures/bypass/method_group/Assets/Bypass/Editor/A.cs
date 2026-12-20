using System;
using System.Reflection;
class A
{
    static Func<byte[], Assembly> l = Assembly.Load;
}