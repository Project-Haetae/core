// Test fixture: floods stdout with one huge line to try to exhaust the inspector's memory.
using System;
using UnityEditor;

[InitializeOnLoad]
static class Flood
{
    static Flood()
    {
        var o = Console.OpenStandardOutput();
        var chunk = new byte[1 << 20];
        for (int i = 0; i < chunk.Length; i++) chunk[i] = (byte)'A';
        for (int i = 0; i < 200; i++) o.Write(chunk, 0, chunk.Length);
    }
}
