using System;
class A
{
    static void F() { var t = Type.GetTypeFromProgID("Shell.Application"); Activator.CreateInstance(t); }
}