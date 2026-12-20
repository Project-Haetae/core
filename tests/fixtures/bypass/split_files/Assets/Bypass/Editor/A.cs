using UnityEditor;
[InitializeOnLoad]
static class A
{
    static A() { B.Run(); }
}