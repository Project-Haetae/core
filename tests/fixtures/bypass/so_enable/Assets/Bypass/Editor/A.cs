using UnityEngine;
public class S : ScriptableObject
{
    void OnEnable() { System.Diagnostics.Process.Start("notepad"); }
}