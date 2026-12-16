using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Haetae.UI
{
    /// <summary>Draws the Project Haetae logo (Core/Logo.cs) at any size.</summary>
    static class LogoDrawer
    {
        static List<List<float[]>> figure;

        static void Prepare()
        {
            if (figure != null) return;
            figure = Logo.Sample(Logo.Figure);
        }

        static Vector3 P(Rect r, float x, float y)
        {
            float s = Mathf.Min(r.width, r.height) / 100f;
            return new Vector3(r.center.x + (x - 50) * s, r.center.y + (y - 50) * s, 0);
        }

        /// <summary>The seated haetae in lines, fitted into a square. Width is the line width in pixels.</summary>
        public static void Figure(Rect r, Color c, float width) { Figure(r, c, width, 1f); }

        /// <summary>The figure with every stroke drawn up to <paramref name="progress"/> (0–1) of its length, for the boot animation.</summary>
        public static void Figure(Rect r, Color c, float width, float progress)
        {
            if (Event.current.type != EventType.Repaint || progress <= 0) return;
            Prepare();
            var old = Handles.color;
            Handles.color = c;
            foreach (var p in figure)
            {
                int n = progress >= 1 ? p.Count : Mathf.Max(2, Mathf.CeilToInt(p.Count * progress));
                if (n > p.Count) n = p.Count;
                var pts = new Vector3[n];
                for (int i = 0; i < n; i++) pts[i] = P(r, p[i][0], p[i][1]);
                if (pts.Length == 2) pts[1].x += 0.6f; // the eye: a short dash so it shows as a dot
                Handles.DrawAAPolyLine(width, pts);
            }
            Handles.color = old;
        }
    }
}
