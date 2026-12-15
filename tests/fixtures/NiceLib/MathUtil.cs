using System.Collections.Generic;

namespace NiceLib
{
    public static class MathUtil
    {
        public static float Lerp(float a, float b, float t) { return a + (b - a) * t; }
        public static List<int> Range(int n) { var l = new List<int>(); for (int i = 0; i < n; i++) l.Add(i); return l; }
    }
}
