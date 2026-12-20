using System.IO;
using System.IO.Compression;
using System.Reflection;
using UnityEditor;
using UnityEngine;
class Tool : EditorWindow
{
    string label = "Avatar";
    int count = 3;
    void OnGUI()
    {
        GUILayout.Label($"{label}: {count} items, {{braces}} {count:N0} {(count > 1 ? "many" : "one")}");
        var asm = Assembly.Load("Assembly-CSharp-Editor");
        using (var f = new FileStream("Assets/Tool/cache.bin", FileMode.Create))
        using (var g = new GZipStream(f, CompressionMode.Compress)) g.WriteByte(1);
        var s = "Tex" + "ture";
        GUIUtility.systemCopyBuffer = label;
        var dirs = new[] { "Assets", "Plugins", "Editor" };
        var rtl = "‫مرحبا‬";
        if (GUILayout.Button("Copy")) EditorGUIUtility.systemCopyBuffer = string.Join(", ", dirs);
    }
}