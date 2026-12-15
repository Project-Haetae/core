using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Haetae
{
    /// <summary>
    /// The Project Haetae logo on a 100×100 grid. The editor draws it with anti-aliased lines and polygons;
    /// tools/cli writes the same shapes out as SVG for the README.
    /// </summary>
    public static class Logo
    {
        /// <summary>A seated haetae in profile, in lines (SVG path syntax, M/L/C only): short horn, curled mane, straight foreleg, curled tail.</summary>
        public static readonly string[] Figure =
        {
            "M 36 21 C 37 15 40 11 45 9",                                            // horn
            "M 39 22 C 31 18 21 22 18 30 C 16 35 18 40 23 41 L 31 41",              // brow, snout, mouth
            "M 25 41 C 25 46 29 48 31 52 C 33 62 31 74 31 88 L 39 88",              // jaw, chest, foreleg
            "M 41 23 C 49 21 55 27 53 33 C 51 38 45 36 46 32",                      // mane curl
            "M 44 40 C 52 38 58 44 56 50 C 54 55 48 53 49 49",                      // mane curl
            "M 56 36 C 63 44 76 50 80 64 C 83 74 82 82 80 88 L 70 88",              // back, haunch
            "M 61 88 C 61 80 65 72 73 68",                                           // hind leg
            "M 81 64 C 90 60 94 50 90 42 C 87 36 80 38 82 43 C 84 47 88 45 88 42", // tail
            "M 26 29 L 27 29",                                                       // eye
        };

        /// <summary>Each figure path as a list of points (Bézier curves sampled), in 0–100 units.</summary>
        public static List<List<float[]>> Sample(string[] paths, int steps = 12)
        {
            var all = new List<List<float[]>>();
            foreach (var p in paths)
            {
                var pts = new List<float[]>();
                var tok = p.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                float cx = 0, cy = 0;
                Func<int, float> f = i => float.Parse(tok[i], CultureInfo.InvariantCulture);
                for (int i = 0; i < tok.Length;)
                {
                    var cmd = tok[i++];
                    if (cmd == "M" || cmd == "L") { cx = f(i); cy = f(i + 1); i += 2; pts.Add(new[] { cx, cy }); }
                    else if (cmd == "C")
                    {
                        float x1 = f(i), y1 = f(i + 1), x2 = f(i + 2), y2 = f(i + 3), x = f(i + 4), y = f(i + 5);
                        i += 6;
                        for (int s = 1; s <= steps; s++)
                        {
                            float t = s / (float)steps, u = 1 - t;
                            pts.Add(new[]
                            {
                                u * u * u * cx + 3 * u * u * t * x1 + 3 * u * t * t * x2 + t * t * t * x,
                                u * u * u * cy + 3 * u * u * t * y1 + 3 * u * t * t * y2 + t * t * t * y,
                            });
                        }
                        cx = x; cy = y;
                    }
                    else throw new FormatException("logo path: " + cmd);
                }
                all.Add(pts);
            }
            return all;
        }

        static string N(float v) { return v.ToString("0.##", CultureInfo.InvariantCulture); }

        /// <summary>SVG of the figure and/or the name side by side (for the README).</summary>
        public static string Svg(string color, bool figure, bool name)
        {
            var body = new StringBuilder();
            float x = 0;
            if (figure)
            {
                body.Append("<g fill=\"none\" stroke=\"" + color + "\" stroke-width=\"4\" stroke-linecap=\"round\" stroke-linejoin=\"round\">");
                foreach (var p in Figure) body.Append("<path d=\"" + p + "\"/>");
                body.Append("</g>");
                x += 104;
            }
            if (name)
            {
                body.Append("<text x=\"" + N(x + 6) + "\" y=\"61\" fill=\"" + color + "\" font-family=\"Segoe UI, Helvetica, Arial, sans-serif\" font-size=\"30\">"
                            + "<tspan font-weight=\"300\">Project </tspan><tspan font-weight=\"700\">Haetae</tspan></text>");
                x += 230;
            }
            return "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 " + N(x) + " 100\" width=\"" + N(x * 1.2f) + "\" height=\"120\">" + body + "</svg>";
        }
    }
}
