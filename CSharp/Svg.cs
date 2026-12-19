// Svg.cs - SVG parser + renderer for .NET Framework 4.x (System.Drawing / GDI+), optional WPF interop.
// No NuGet / third-party files. Compile with /define:NOWPF to drop the WPF interop.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace ImageLib
{
    /// <summary>One node of the parsed SVG document.</summary>
    public sealed class SvgElement
    {
        public string Name;                 // local name: "g", "path", "#text" ...
        public string Id;
        public string Text;                 // for "#text" nodes
        public SvgElement Parent;
        public readonly List<SvgElement> Children = new List<SvgElement>();
        /// <summary>Raw attributes (xlink:href is stored as "href").</summary>
        public readonly Dictionary<string, string> Attributes = new Dictionary<string, string>();
        /// <summary>Cascaded CSS declarations (style sheets + style="" attribute), beats presentation attributes.</summary>
        public readonly Dictionary<string, string> Style = new Dictionary<string, string>();
        public string[] Classes = new string[0];
        /// <summary>Basic geometry from attributes in px (x,y,width,height / cx,cy,r ...). Use Svg.GetBounds for exact bounds.</summary>
        public double X, Y, Width, Height;
        internal int Index;

        public string GetAttribute(string name)
        {
            string v; if (Style.TryGetValue(name, out v)) return v;
            if (Attributes.TryGetValue(name, out v)) return v; return null;
        }
        public override string ToString() { return "<" + Name + (Id != null ? " id=" + Id : "") + ">"; }
    }

    internal static class SvgUtil
    {
        public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        public static readonly Regex NumRe = new Regex(@"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?", RegexOptions.Compiled);

        public static float[] Numbers(string s)
        {
            if (s == null) return new float[0];
            MatchCollection mc = NumRe.Matches(s); float[] r = new float[mc.Count];
            for (int i = 0; i < r.Length; i++) r[i] = (float)double.Parse(mc[i].Value, Inv);
            return r;
        }

        public static bool TryNum(string s, out double v)
        {
            return double.TryParse(s == null ? "" : s.Trim(), NumberStyles.Float, Inv, out v);
        }
        public static double Num(string s, double def) { double v; return TryNum(s, out v) ? v : def; }

        /// <summary>Length in px (96 dpi). refSize is used for %; fontSize for em/ex.</summary>
        public static double Length(string s, double refSize, double fontSize, double def)
        {
            if (s == null) return def; s = s.Trim(); if (s.Length == 0) return def;
            Match m = NumRe.Match(s); if (!m.Success || m.Index != 0) return def;
            double v = double.Parse(m.Value, Inv); string u = s.Substring(m.Length).Trim().ToLowerInvariant();
            switch (u)
            {
                case "": case "px": return v;
                case "pt": return v * 96.0 / 72.0;
                case "pc": return v * 16;
                case "mm": return v * 96.0 / 25.4;
                case "cm": return v * 96.0 / 2.54;
                case "in": return v * 96;
                case "em": return v * fontSize;
                case "ex": return v * fontSize * 0.5;
                case "rem": return v * 16;
                case "%": return v * refSize / 100.0;
                case "vw": case "vh": return v;
            }
            return v;
        }

        static Dictionary<string, int> _named;
        const string NamedColors = "aliceblue f0f8ff antiquewhite faebd7 aqua 00ffff aquamarine 7fffd4 azure f0ffff beige f5f5dc bisque ffe4c4 black 000000 blanchedalmond ffebcd blue 0000ff blueviolet 8a2be2 brown a52a2a burlywood deb887 cadetblue 5f9ea0 chartreuse 7fff00 chocolate d2691e coral ff7f50 cornflowerblue 6495ed cornsilk fff8dc crimson dc143c cyan 00ffff darkblue 00008b darkcyan 008b8b darkgoldenrod b8860b darkgray a9a9a9 darkgreen 006400 darkgrey a9a9a9 darkkhaki bdb76b darkmagenta 8b008b darkolivegreen 556b2f darkorange ff8c00 darkorchid 9932cc darkred 8b0000 darksalmon e9967a darkseagreen 8fbc8f darkslateblue 483d8b darkslategray 2f4f4f darkslategrey 2f4f4f darkturquoise 00ced1 darkviolet 9400d3 deeppink ff1493 deepskyblue 00bfff dimgray 696969 dimgrey 696969 dodgerblue 1e90ff firebrick b22222 floralwhite fffaf0 forestgreen 228b22 fuchsia ff00ff gainsboro dcdcdc ghostwhite f8f8ff gold ffd700 goldenrod daa520 gray 808080 grey 808080 green 008000 greenyellow adff2f honeydew f0fff0 hotpink ff69b4 indianred cd5c5c indigo 4b0082 ivory fffff0 khaki f0e68c lavender e6e6fa lavenderblush fff0f5 lawngreen 7cfc00 lemonchiffon fffacd lightblue add8e6 lightcoral f08080 lightcyan e0ffff lightgoldenrodyellow fafad2 lightgray d3d3d3 lightgreen 90ee90 lightgrey d3d3d3 lightpink ffb6c1 lightsalmon ffa07a lightseagreen 20b2aa lightskyblue 87cefa lightslategray 778899 lightslategrey 778899 lightsteelblue b0c4de lightyellow ffffe0 lime 00ff00 limegreen 32cd32 linen faf0e6 magenta ff00ff maroon 800000 mediumaquamarine 66cdaa mediumblue 0000cd mediumorchid ba55d3 mediumpurple 9370db mediumseagreen 3cb371 mediumslateblue 7b68ee mediumspringgreen 00fa9a mediumturquoise 48d1cc mediumvioletred c71585 midnightblue 191970 mintcream f5fffa mistyrose ffe4e1 moccasin ffe4b5 navajowhite ffdead navy 000080 oldlace fdf5e6 olive 808000 olivedrab 6b8e23 orange ffa500 orangered ff4500 orchid da70d6 palegoldenrod eee8aa palegreen 98fb98 paleturquoise afeeee palevioletred db7093 papayawhip ffefd5 peachpuff ffdab9 peru cd853f pink ffc0cb plum dda0dd powderblue b0e0e6 purple 800080 rebeccapurple 663399 red ff0000 rosybrown bc8f8f royalblue 4169e1 saddlebrown 8b4513 salmon fa8072 sandybrown f4a460 seagreen 2e8b57 seashell fff5ee sienna a0522d silver c0c0c0 skyblue 87ceeb slateblue 6a5acd slategray 708090 slategrey 708090 snow fffafa springgreen 00ff7f steelblue 4682b4 tan d2b48c teal 008080 thistle d8bfd8 tomato ff6347 turquoise 40e0d0 violet ee82ee wheat f5deb3 white ffffff whitesmoke f5f5f5 yellow ffff00 yellowgreen 9acd32";

        static double ParseCh(string t, double scale)
        {
            t = t.Trim(); if (t.EndsWith("%")) return double.Parse(t.Substring(0, t.Length - 1), Inv) * scale / 100.0;
            return double.Parse(t, Inv);
        }

        static Color Hsl(double h, double s, double l, int a)
        {
            h = ((h % 360) + 360) % 360 / 360.0; s = Math.Max(0, Math.Min(1, s)); l = Math.Max(0, Math.Min(1, l));
            double q = l < 0.5 ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
            Func<double, double> f = delegate(double t)
            {
                if (t < 0) t += 1; if (t > 1) t -= 1;
                if (t < 1.0 / 6) return p + (q - p) * 6 * t; if (t < 0.5) return q; if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6; return p;
            };
            return Color.FromArgb(a, (int)Math.Round(f(h + 1.0 / 3) * 255), (int)Math.Round(f(h) * 255), (int)Math.Round(f(h - 1.0 / 3) * 255));
        }

        public static bool TryColor(string s, out Color c)
        {
            c = Color.Black; if (s == null) return false;
            s = s.Trim(); if (s.Length == 0) return false;
            string l = s.ToLowerInvariant();
            try
            {
                if (l[0] == '#')
                {
                    string h = l.Substring(1); int v;
                    if (h.Length == 3 || h.Length == 4)
                    {
                        string e = ""; foreach (char ch in h) e += ch.ToString() + ch.ToString(); h = e;
                    }
                    if (h.Length == 6) { v = Convert.ToInt32(h, 16); c = Color.FromArgb(255, (v >> 16) & 255, (v >> 8) & 255, v & 255); return true; }
                    if (h.Length == 8) { long lv = Convert.ToInt64(h, 16); c = Color.FromArgb((int)(lv & 255), (int)((lv >> 24) & 255), (int)((lv >> 16) & 255), (int)((lv >> 8) & 255)); return true; }
                    return false;
                }
                if (l == "transparent") { c = Color.FromArgb(0, 0, 0, 0); return true; }
                int p = l.IndexOf('(');
                if (p > 0 && l.EndsWith(")"))
                {
                    string fn = l.Substring(0, p).Trim(); string[] a = l.Substring(p + 1, l.Length - p - 2).Split(new char[] { ',', ' ', '/' }, StringSplitOptions.RemoveEmptyEntries);
                    if (a.Length < 3) return false;
                    double al = a.Length > 3 ? ParseCh(a[3], 1) : 1; if (a.Length > 3 && !a[3].Trim().EndsWith("%") && false) al = 1;
                    int ai = (int)Math.Round(Math.Max(0, Math.Min(1, al)) * 255);
                    if (fn == "rgb" || fn == "rgba")
                    {
                        c = Color.FromArgb(ai, Clamp255(ParseCh(a[0], 255)), Clamp255(ParseCh(a[1], 255)), Clamp255(ParseCh(a[2], 255))); return true;
                    }
                    if (fn == "hsl" || fn == "hsla") { c = Hsl(double.Parse(a[0].Replace("deg", ""), Inv), ParseCh(a[1], 1), ParseCh(a[2], 1), ai); return true; }
                    return false;
                }
            }
            catch { return false; }
            if (_named == null)
            {
                Dictionary<string, int> d = new Dictionary<string, int>(); string[] t = NamedColors.Split(' ');
                for (int i = 0; i + 1 < t.Length; i += 2) d[t[i]] = Convert.ToInt32(t[i + 1], 16);
                _named = d;
            }
            int nv; if (_named.TryGetValue(l, out nv)) { c = Color.FromArgb(255, (nv >> 16) & 255, (nv >> 8) & 255, nv & 255); return true; }
            return false;
        }
        static int Clamp255(double v) { return (int)Math.Max(0, Math.Min(255, Math.Round(v))); }
    }

    // ------------------------------------------------------------------ CSS
    internal sealed class SvgCompound
    {
        public string Tag, Id; public char Comb = ' ';
        public List<string> Classes = new List<string>();
        public List<string[]> Attrs = new List<string[]>();   // name, op, value
        public List<string> Pseudos = new List<string>();
        public List<SvgCompound> Nots = new List<SvgCompound>();
    }
    internal sealed class SvgSel { public List<SvgCompound> Parts = new List<SvgCompound>(); public int Spec; public List<KeyValuePair<string, string>> Decls; public int Order; public bool[] Imp; }
    internal sealed class SvgKeyframe { public double Offset; public Dictionary<string, string> Props = new Dictionary<string, string>(); }

    internal sealed class SvgCss
    {
        public readonly List<SvgSel> Rules = new List<SvgSel>();
        public readonly Dictionary<string, List<SvgKeyframe>> Keyframes = new Dictionary<string, List<SvgKeyframe>>();
        Dictionary<string, List<SvgSel>> byId = new Dictionary<string, List<SvgSel>>(), byClass = new Dictionary<string, List<SvgSel>>(), byTag = new Dictionary<string, List<SvgSel>>();
        List<SvgSel> universal = new List<SvgSel>(); int order;

        public static string StripComments(string s) { return Regex.Replace(s, @"/\*.*?\*/", "", RegexOptions.Singleline); }

        public static List<KeyValuePair<string, string>> ParseDecls(string body, List<bool> imp)
        {
            List<KeyValuePair<string, string>> r = new List<KeyValuePair<string, string>>();
            foreach (string d in SplitTop(body, ';'))
            {
                int c = d.IndexOf(':'); if (c <= 0) continue;
                string n = d.Substring(0, c).Trim(); string v = d.Substring(c + 1).Trim();
                if (!n.StartsWith("--")) n = n.ToLowerInvariant();
                bool im = false;
                int bi = v.IndexOf("!important", StringComparison.OrdinalIgnoreCase);
                if (bi >= 0) { im = true; v = v.Substring(0, bi).Trim(); }
                if (n.Length == 0) continue;
                r.Add(new KeyValuePair<string, string>(n, v)); if (imp != null) imp.Add(im);
            }
            return r;
        }

        public static List<string> SplitTop(string s, char sep)
        {
            List<string> r = new List<string>(); int depth = 0; char q = '\0'; int st = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (q != '\0') { if (c == q) q = '\0'; continue; }
                if (c == '"' || c == '\'') q = c;
                else if (c == '(' || c == '[') depth++;
                else if (c == ')' || c == ']') depth--;
                else if (c == sep && depth == 0) { r.Add(s.Substring(st, i - st)); st = i + 1; }
            }
            r.Add(s.Substring(st)); return r;
        }

        static int MatchBrace(string s, int open)
        {
            int d = 0; for (int i = open; i < s.Length; i++) { if (s[i] == '{') d++; else if (s[i] == '}') { d--; if (d == 0) return i; } }
            return s.Length - 1;
        }

        public void AddSheet(string css)
        {
            css = StripComments(css); int i = 0;
            while (i < css.Length)
            {
                while (i < css.Length && char.IsWhiteSpace(css[i])) i++;
                if (i >= css.Length) break;
                if (css[i] == '@')
                {
                    int b = css.IndexOf('{', i), sc = css.IndexOf(';', i);
                    if (b < 0 || (sc >= 0 && sc < b)) { i = (sc < 0 ? css.Length : sc + 1); continue; }
                    string head = css.Substring(i + 1, b - i - 1).Trim().ToLowerInvariant(); int e = MatchBrace(css, b);
                    if (head.Contains("keyframes"))
                    {
                        string name = head.Substring(head.IndexOf("keyframes") + 9).Trim();
                        string nameOrig = css.Substring(i + 1, b - i - 1).Trim(); nameOrig = nameOrig.Substring(nameOrig.ToLowerInvariant().IndexOf("keyframes") + 9).Trim();
                        ParseKeyframes(nameOrig.Trim('"', '\''), css.Substring(b + 1, e - b - 1));
                    }
                    i = e + 1; continue;
                }
                int ob = css.IndexOf('{', i); if (ob < 0) break; int cb = MatchBrace(css, ob);
                string sel = css.Substring(i, ob - i); string body = css.Substring(ob + 1, cb - ob - 1);
                AddRule(sel, body); i = cb + 1;
            }
        }

        void ParseKeyframes(string name, string body)
        {
            List<SvgKeyframe> list = new List<SvgKeyframe>(); int i = 0;
            while (i < body.Length)
            {
                int ob = body.IndexOf('{', i); if (ob < 0) break; int cb = MatchBrace(body, ob);
                string sels = body.Substring(i, ob - i); List<bool> imp = new List<bool>();
                List<KeyValuePair<string, string>> ds = ParseDecls(body.Substring(ob + 1, cb - ob - 1), imp);
                foreach (string s in sels.Split(','))
                {
                    string t = s.Trim().ToLowerInvariant(); double off;
                    if (t == "from") off = 0; else if (t == "to") off = 1; else { double v; if (!SvgUtil.TryNum(t.TrimEnd('%'), out v)) continue; off = v / 100.0; }
                    SvgKeyframe kf = new SvgKeyframe(); kf.Offset = off;
                    foreach (KeyValuePair<string, string> kv in ds) kf.Props[kv.Key] = kv.Value;
                    list.Add(kf);
                }
                i = cb + 1;
            }
            list.Sort(delegate(SvgKeyframe a, SvgKeyframe b) { return a.Offset.CompareTo(b.Offset); });
            Keyframes[name] = list;
        }

        void AddRule(string selText, string body)
        {
            List<bool> imp = new List<bool>(); List<KeyValuePair<string, string>> ds = ParseDecls(body, imp);
            foreach (string st in SplitTop(selText, ','))
            {
                SvgSel s = ParseSelector(st.Trim()); if (s == null) continue;
                s.Decls = ds; s.Imp = imp.ToArray(); s.Order = order++; Rules.Add(s);
                SvgCompound last = s.Parts[s.Parts.Count - 1];
                if (last.Id != null) Add(byId, last.Id, s);
                else if (last.Classes.Count > 0) Add(byClass, last.Classes[0], s);
                else if (last.Tag != null && last.Tag != "*") Add(byTag, last.Tag, s);
                else universal.Add(s);
            }
        }
        static void Add(Dictionary<string, List<SvgSel>> d, string k, SvgSel s)
        { List<SvgSel> l; if (!d.TryGetValue(k, out l)) { l = new List<SvgSel>(); d[k] = l; } l.Add(s); }

        static string Ident(string s, ref int i)
        {
            int st = i; while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '-' || s[i] == '_' || s[i] == '\\' || s[i] > 127)) i++;
            return s.Substring(st, i - st);
        }

        static SvgSel ParseSelector(string s)
        {
            if (s.Length == 0) return null; SvgSel sel = new SvgSel(); int i = 0; char comb = ' '; int ids = 0, cls = 0, tags = 0;
            while (i < s.Length)
            {
                SvgCompound c = ParseCompound(s, ref i, ref ids, ref cls, ref tags); if (c == null) return null;
                c.Comb = comb; sel.Parts.Add(c);
                bool ws = false; while (i < s.Length && char.IsWhiteSpace(s[i])) { i++; ws = true; }
                comb = ' ';
                if (i < s.Length && (s[i] == '>' || s[i] == '+' || s[i] == '~')) { comb = s[i]; i++; while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }
                else if (!ws && i < s.Length) return null;
            }
            sel.Spec = ids * 10000 + cls * 100 + tags; return sel.Parts.Count > 0 ? sel : null;
        }

        static SvgCompound ParseCompound(string s, ref int i, ref int ids, ref int cls, ref int tags)
        {
            SvgCompound c = new SvgCompound(); int start = i;
            while (i < s.Length)
            {
                char ch = s[i];
                if (ch == '*') { c.Tag = "*"; i++; }
                else if (ch == '#') { i++; c.Id = Ident(s, ref i); ids++; }
                else if (ch == '.') { i++; c.Classes.Add(Ident(s, ref i)); cls++; }
                else if (ch == '[')
                {
                    int e = s.IndexOf(']', i); if (e < 0) return null; string t = s.Substring(i + 1, e - i - 1); i = e + 1;
                    Match m = Regex.Match(t, @"^\s*([\w:-]+)\s*(?:([~|^$*]?=)\s*(?:""([^""]*)""|'([^']*)'|([^\s\]]*)))?\s*$");
                    if (!m.Success) return null;
                    string val = m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Success ? m.Groups[4].Value : m.Groups[5].Value;
                    c.Attrs.Add(new string[] { m.Groups[1].Value, m.Groups[2].Success ? m.Groups[2].Value : "", val }); cls++;
                }
                else if (ch == ':')
                {
                    i++; if (i < s.Length && s[i] == ':') i++;
                    string name = Ident(s, ref i).ToLowerInvariant(); string arg = null;
                    if (i < s.Length && s[i] == '(')
                    {
                        int d = 0, st = i; for (; i < s.Length; i++) { if (s[i] == '(') d++; else if (s[i] == ')') { d--; if (d == 0) { i++; break; } } }
                        arg = s.Substring(st + 1, i - st - 2);
                    }
                    if (name == "not" && arg != null) { int a = 0, b = 0, cc = 0, k = 0; SvgCompound n = ParseCompound(arg.Trim(), ref k, ref a, ref b, ref cc); if (n != null) { c.Nots.Add(n); cls++; } }
                    else { c.Pseudos.Add(arg == null ? name : name + "(" + arg.Trim() + ")"); cls++; }
                }
                else if (char.IsLetter(ch) || ch == '_') { c.Tag = Ident(s, ref i); tags++; }
                else break;
            }
            return i == start ? null : c;
        }

        static List<SvgElement> Sibs(SvgElement e)
        {
            List<SvgElement> r = new List<SvgElement>(); if (e.Parent == null) { r.Add(e); return r; }
            foreach (SvgElement c in e.Parent.Children) if (c.Name != "#text") r.Add(c); return r;
        }

        static bool Nth(string expr, int idx)
        {
            expr = expr.Replace(" ", "").ToLowerInvariant(); int a = 0, b = 0;
            if (expr == "odd") { a = 2; b = 1; } else if (expr == "even") { a = 2; b = 0; }
            else
            {
                int n = expr.IndexOf('n');
                if (n < 0) { if (!int.TryParse(expr, out b)) return false; }
                else
                {
                    string sa = expr.Substring(0, n); a = sa == "" || sa == "+" ? 1 : sa == "-" ? -1 : int.Parse(sa);
                    string sb = expr.Substring(n + 1); b = sb == "" ? 0 : int.Parse(sb.TrimStart('+'));
                }
            }
            if (a == 0) return idx == b; int k = idx - b; return k % a == 0 && k / a >= 0;
        }

        static bool MatchCompound(SvgCompound c, SvgElement e)
        {
            if (c.Tag != null && c.Tag != "*" && c.Tag != e.Name) return false;
            if (c.Id != null && c.Id != e.Id) return false;
            foreach (string k in c.Classes) if (Array.IndexOf(e.Classes, k) < 0) return false;
            foreach (string[] a in c.Attrs)
            {
                string v = a[0] == "id" ? e.Id : a[0] == "class" ? string.Join(" ", e.Classes) : (e.Attributes.ContainsKey(a[0]) ? e.Attributes[a[0]] : null);
                if (v == null) return false;
                switch (a[1])
                {
                    case "": break;
                    case "=": if (v != a[2]) return false; break;
                    case "~=": if (Array.IndexOf(v.Split(' '), a[2]) < 0) return false; break;
                    case "|=": if (v != a[2] && !v.StartsWith(a[2] + "-")) return false; break;
                    case "^=": if (!v.StartsWith(a[2])) return false; break;
                    case "$=": if (!v.EndsWith(a[2])) return false; break;
                    case "*=": if (v.IndexOf(a[2]) < 0) return false; break;
                }
            }
            foreach (SvgCompound n in c.Nots) if (MatchCompound(n, e)) return false;
            foreach (string p in c.Pseudos)
            {
                List<SvgElement> sb;
                if (p == "root") { if (e.Parent != null) return false; }
                else if (p == "first-child") { sb = Sibs(e); if (sb[0] != e) return false; }
                else if (p == "last-child") { sb = Sibs(e); if (sb[sb.Count - 1] != e) return false; }
                else if (p == "only-child") { if (Sibs(e).Count != 1) return false; }
                else if (p.StartsWith("nth-child(")) { sb = Sibs(e); if (!Nth(p.Substring(10, p.Length - 11), sb.IndexOf(e) + 1)) return false; }
                else if (p.StartsWith("nth-last-child(")) { sb = Sibs(e); if (!Nth(p.Substring(15, p.Length - 16), sb.Count - sb.IndexOf(e))) return false; }
                else return false;
            }
            return true;
        }

        static bool Match(SvgSel s, int idx, SvgElement e)
        {
            SvgCompound c = s.Parts[idx]; if (!MatchCompound(c, e)) return false;
            if (idx == 0) return true;
            switch (c.Comb)
            {
                case '>': return e.Parent != null && Match(s, idx - 1, e.Parent);
                case '+': { List<SvgElement> sb = Sibs(e); int k = sb.IndexOf(e); return k > 0 && Match(s, idx - 1, sb[k - 1]); }
                case '~': { List<SvgElement> sb = Sibs(e); int k = sb.IndexOf(e); for (int j = 0; j < k; j++) if (Match(s, idx - 1, sb[j])) return true; return false; }
                default: for (SvgElement p = e.Parent; p != null; p = p.Parent) if (Match(s, idx - 1, p)) return true; return false;
            }
        }

        /// <summary>Applies matching rules + inline style to e.Style.</summary>
        public void Apply(SvgElement e)
        {
            List<SvgSel> cand = new List<SvgSel>(); List<SvgSel> l;
            if (e.Id != null && byId.TryGetValue(e.Id, out l)) cand.AddRange(l);
            foreach (string c in e.Classes) if (byClass.TryGetValue(c, out l)) cand.AddRange(l);
            if (byTag.TryGetValue(e.Name, out l)) cand.AddRange(l);
            cand.AddRange(universal);
            List<SvgSel> hit = new List<SvgSel>();
            foreach (SvgSel s in cand) if (!hit.Contains(s) && Match(s, s.Parts.Count - 1, e)) hit.Add(s);
            hit.Sort(delegate(SvgSel a, SvgSel b) { int c = a.Spec.CompareTo(b.Spec); return c != 0 ? c : a.Order.CompareTo(b.Order); });
            foreach (SvgSel s in hit) for (int i = 0; i < s.Decls.Count; i++) if (!s.Imp[i]) e.Style[s.Decls[i].Key] = s.Decls[i].Value;
            string inl; List<bool> ii = new List<bool>(); List<KeyValuePair<string, string>> inline = null;
            if (e.Attributes.TryGetValue("style", out inl)) inline = ParseDecls(StripComments(inl), ii);
            if (inline != null) for (int i = 0; i < inline.Count; i++) if (!ii[i]) e.Style[inline[i].Key] = inline[i].Value;
            foreach (SvgSel s in hit) for (int i = 0; i < s.Decls.Count; i++) if (s.Imp[i]) e.Style[s.Decls[i].Key] = s.Decls[i].Value;
            if (inline != null) for (int i = 0; i < inline.Count; i++) if (ii[i]) e.Style[inline[i].Key] = inline[i].Value;
        }
    }

    // ------------------------------------------------------------------ animation
    internal sealed class SvgAnim
    {
        public SvgElement Target; public string Kind, Attr, From, To, By, CalcMode, Type, Path, Rotate;
        public string[] Values; public double[] KeyTimes, KeySplines, Begins;
        public double Dur = -1, RepeatCount = 1, RepeatDur = -1;
        public bool Freeze, Sum;
    }
    internal sealed class SvgCssAnim
    {
        public SvgElement Target; public List<SvgKeyframe> Frames; public double Dur, Delay, Count = 1;
        public string Direction = "normal", Fill = "none", Timing = "ease";
    }

    internal sealed class SvgAnimSet
    {
        public readonly List<SvgAnim> Smil = new List<SvgAnim>();
        public readonly List<SvgCssAnim> Css = new List<SvgCssAnim>();
        public double Duration;
        public bool Any { get { return Smil.Count > 0 || Css.Count > 0; } }

        // ---------- parsing
        public static double Clock(string s)
        {
            if (s == null) return double.NaN; s = s.Trim().ToLowerInvariant();
            if (s == "indefinite") return double.PositiveInfinity; if (s.Length == 0) return double.NaN;
            double v;
            if (s.IndexOf(':') > 0)
            {
                string[] p = s.Split(':'); double t = 0;
                foreach (string q in p) { if (!SvgUtil.TryNum(q, out v)) return double.NaN; t = t * 60 + v; }
                return t;
            }
            string[,] u = { { "ms", "0.001" }, { "min", "60" }, { "s", "1" }, { "h", "3600" } };
            for (int i = 0; i < 4; i++)
                if (s.EndsWith(u[i, 0])) { if (SvgUtil.TryNum(s.Substring(0, s.Length - u[i, 0].Length), out v)) return v * double.Parse(u[i, 1], SvgUtil.Inv); return double.NaN; }
            return SvgUtil.TryNum(s, out v) ? v : double.NaN;
        }

        static double[] ClockList(string s)
        {
            List<double> r = new List<double>();
            if (s != null) foreach (string p in s.Split(';')) { double v = Clock(p); if (!double.IsNaN(v) && !double.IsInfinity(v)) r.Add(v); }
            return r.ToArray();
        }

        public void CollectSmil(SvgElement root, Dictionary<string, SvgElement> ids)
        {
            Walk(root, ids);
        }

        void Walk(SvgElement e, Dictionary<string, SvgElement> ids)
        {
            if (e.Name == "animate" || e.Name == "set" || e.Name == "animateTransform" || e.Name == "animateMotion")
            {
                SvgAnim a = new SvgAnim(); a.Kind = e.Name; Dictionary<string, string> at = e.Attributes;
                string h; SvgElement t = e.Parent;
                if (at.TryGetValue("href", out h) && h.StartsWith("#") && ids.ContainsKey(h.Substring(1))) t = ids[h.Substring(1)];
                a.Target = t;
                at.TryGetValue("attributeName", out a.Attr);
                if (a.Kind == "animateTransform") a.Attr = "transform";
                at.TryGetValue("from", out a.From); at.TryGetValue("to", out a.To); at.TryGetValue("by", out a.By);
                at.TryGetValue("calcMode", out a.CalcMode); at.TryGetValue("type", out a.Type); at.TryGetValue("rotate", out a.Rotate);
                at.TryGetValue("path", out a.Path);
                string v; if (at.TryGetValue("values", out v)) a.Values = v.Split(';').Select2();
                if (at.TryGetValue("keyTimes", out v)) a.KeyTimes = DoubleList(v, ';');
                if (at.TryGetValue("keySplines", out v)) a.KeySplines = DoubleList(v.Replace(';', ' ').Replace(',', ' '), ' ');
                a.Begins = at.TryGetValue("begin", out v) ? ClockList(v) : new double[] { 0 };
                if (at.TryGetValue("dur", out v)) { double d = Clock(v); a.Dur = double.IsNaN(d) ? -1 : d; }
                if (at.TryGetValue("repeatCount", out v)) { double d = v.Trim() == "indefinite" ? double.PositiveInfinity : SvgUtil.Num(v, 1); a.RepeatCount = d; }
                if (at.TryGetValue("repeatDur", out v)) { double d = Clock(v); if (!double.IsNaN(d)) a.RepeatDur = d; }
                a.Freeze = at.TryGetValue("fill", out v) && v == "freeze";
                a.Sum = at.TryGetValue("additive", out v) && v == "sum";
                if (a.Kind == "animateMotion") a.Attr = "transform";
                if (a.Kind == "animateMotion" && a.Path == null)
                    foreach (SvgElement c in e.Children) if (c.Name == "mpath") { string mh; if (c.Attributes.TryGetValue("href", out mh) && mh.StartsWith("#") && ids.ContainsKey(mh.Substring(1))) ids[mh.Substring(1)].Attributes.TryGetValue("d", out a.Path); }
                if (a.Target != null && a.Attr != null && a.Begins.Length > 0) Smil.Add(a);
            }
            foreach (SvgElement c in e.Children) Walk(c, ids);
        }

        static double[] DoubleList(string s, char sep)
        {
            List<double> r = new List<double>(); foreach (string p in s.Split(sep)) { double v; if (SvgUtil.TryNum(p, out v)) r.Add(v); } return r.ToArray();
        }

        public void CollectCss(SvgElement e, SvgCss css)
        {
            string nm = e.GetAttribute("animation-name"), sh = e.GetAttribute("animation");
            if (nm != null || sh != null)
            {
                List<string> names = new List<string>(), durs = new List<string>(), dels = new List<string>(), cnts = new List<string>(), dirs = new List<string>(), fills = new List<string>(), tims = new List<string>();
                if (sh != null)
                    foreach (string one in SvgCss.SplitTop(sh, ','))
                    {
                        string nme = null, dur = null, del = null, cnt = null, dir = "normal", fill = "none", tim = "ease";
                        foreach (string tk in SplitSpaces(one))
                        {
                            string t = tk.ToLowerInvariant(); double dv;
                            if (t.EndsWith("ms") || (t.EndsWith("s") && SvgUtil.TryNum(t.Substring(0, t.Length - 1), out dv))) { if (dur == null) dur = t; else del = t; }
                            else if (t == "infinite" || SvgUtil.TryNum(t, out dv)) cnt = t;
                            else if (t == "normal" || t == "reverse" || t == "alternate" || t == "alternate-reverse") dir = t;
                            else if (t == "none" && nme == null && false) { }
                            else if (t == "forwards" || t == "backwards" || t == "both") fill = t;
                            else if (t == "linear" || t == "ease" || t == "ease-in" || t == "ease-out" || t == "ease-in-out" || t.StartsWith("cubic-bezier") || t.StartsWith("steps") || t == "step-start" || t == "step-end") tim = t;
                            else if (t == "running" || t == "paused" || t == "none") { }
                            else nme = tk;
                        }
                        names.Add(nme); durs.Add(dur); dels.Add(del); cnts.Add(cnt); dirs.Add(dir); fills.Add(fill); tims.Add(tim);
                    }
                if (nm != null) { names.Clear(); foreach (string n in SvgCss.SplitTop(nm, ',')) names.Add(n.Trim()); }
                string v;
                v = e.GetAttribute("animation-duration"); if (v != null) { durs.Clear(); foreach (string x in SvgCss.SplitTop(v, ',')) durs.Add(x.Trim()); }
                v = e.GetAttribute("animation-delay"); if (v != null) { dels.Clear(); foreach (string x in SvgCss.SplitTop(v, ',')) dels.Add(x.Trim()); }
                v = e.GetAttribute("animation-iteration-count"); if (v != null) { cnts.Clear(); foreach (string x in SvgCss.SplitTop(v, ',')) cnts.Add(x.Trim()); }
                v = e.GetAttribute("animation-direction"); if (v != null) { dirs.Clear(); foreach (string x in SvgCss.SplitTop(v, ',')) dirs.Add(x.Trim()); }
                v = e.GetAttribute("animation-fill-mode"); if (v != null) { fills.Clear(); foreach (string x in SvgCss.SplitTop(v, ',')) fills.Add(x.Trim()); }
                v = e.GetAttribute("animation-timing-function"); if (v != null) { tims.Clear(); foreach (string x in SvgCss.SplitTop(v, ',')) tims.Add(x.Trim()); }
                for (int i = 0; i < names.Count; i++)
                {
                    List<SvgKeyframe> kf; if (names[i] == null || !css.Keyframes.TryGetValue(names[i], out kf)) continue;
                    SvgCssAnim a = new SvgCssAnim(); a.Target = e; a.Frames = kf;
                    a.Dur = Clock(Pick(durs, i, "0s")); if (double.IsNaN(a.Dur)) a.Dur = 0;
                    a.Delay = Clock(Pick(dels, i, "0s")); if (double.IsNaN(a.Delay)) a.Delay = 0;
                    string c = Pick(cnts, i, "1"); a.Count = c == "infinite" ? double.PositiveInfinity : SvgUtil.Num(c, 1);
                    a.Direction = Pick(dirs, i, "normal"); a.Fill = Pick(fills, i, "none"); a.Timing = Pick(tims, i, "ease");
                    if (a.Dur > 0) Css.Add(a);
                }
            }
            foreach (SvgElement c in e.Children) CollectCss(c, css);
        }

        static string Pick(List<string> l, int i, string def) { if (l.Count == 0) return def; string s = l[i % l.Count]; return s == null ? def : s; }
        static List<string> SplitSpaces(string s) { return SvgCss.SplitTop(s.Trim().Replace('\t', ' '), ' ').FindAll(delegate(string x) { return x.Trim().Length > 0; }); }

        public void ComputeDuration()
        {
            double fin = 0; long lcm = 1; double maxInf = 0; bool anyInf = false;
            Action<double, double, bool> add = delegate(double start, double cycle, bool inf)
            {
                if (inf) { anyInf = true; maxInf = Math.Max(maxInf, cycle); long ms = (long)Math.Round(cycle * 1000); if (ms > 0) lcm = Lcm(lcm, ms); fin = Math.Max(fin, start + cycle); }
                else fin = Math.Max(fin, start + cycle);
            };
            foreach (SvgAnim a in Smil)
            {
                if (a.Kind == "set" && a.Dur < 0) continue; if (a.Dur <= 0) continue;
                double b = a.Begins[0];
                if (a.RepeatDur >= 0) add(b, a.RepeatDur, false);
                else if (double.IsInfinity(a.RepeatCount)) add(b, a.Dur, true);
                else add(b, a.Dur * a.RepeatCount, false);
            }
            foreach (SvgCssAnim a in Css)
            {
                double c = a.Dur * (a.Direction.StartsWith("alternate") ? 2 : 1);
                if (double.IsInfinity(a.Count)) add(a.Delay, c, true); else add(a.Delay, a.Dur * a.Count, false);
            }
            Duration = fin;
            if (anyInf) { double l = lcm / 1000.0; Duration = Math.Max(fin, l <= 120 ? l : maxInf); }
        }
        static long Gcd(long a, long b) { while (b != 0) { long t = a % b; a = b; b = t; } return a; }
        static long Lcm(long a, long b) { long r = a / Gcd(a, b) * b; return r > 1000000000L ? 1000000000L : r; }

        // ---------- evaluation
        public Dictionary<SvgElement, Dictionary<string, string>> Evaluate(double t)
        {
            Dictionary<SvgElement, Dictionary<string, string>> ov = new Dictionary<SvgElement, Dictionary<string, string>>();
            foreach (SvgAnim a in Smil) EvalSmil(a, t, ov);
            foreach (SvgCssAnim a in Css) EvalCss(a, t, ov);
            return ov;
        }

        static string Cur(Dictionary<SvgElement, Dictionary<string, string>> ov, SvgElement e, string n)
        {
            Dictionary<string, string> d; string v; if (ov.TryGetValue(e, out d) && d.TryGetValue(n, out v)) return v; return e.GetAttribute(n);
        }
        static void Put(Dictionary<SvgElement, Dictionary<string, string>> ov, SvgElement e, string n, string v)
        {
            Dictionary<string, string> d; if (!ov.TryGetValue(e, out d)) { d = new Dictionary<string, string>(); ov[e] = d; } d[n] = v;
        }

        void EvalSmil(SvgAnim a, double t, Dictionary<SvgElement, Dictionary<string, string>> ov)
        {
            double b = double.NaN; foreach (double x in a.Begins) if (x <= t && (double.IsNaN(b) || x > b)) b = x;
            if (double.IsNaN(b)) return;
            double local = t - b; double frac;
            if (a.Kind == "set" && a.Dur < 0) { Put(ov, a.Target, a.Attr, a.To); return; }
            if (a.Dur <= 0) return;
            double total = a.RepeatDur >= 0 ? a.RepeatDur : a.Dur * a.RepeatCount;
            if (!double.IsInfinity(total) && local >= total)
            {
                if (!a.Freeze) return;
                double lastFrac = (total / a.Dur) - Math.Floor(total / a.Dur); frac = lastFrac < 1e-9 ? 1 : lastFrac;
            }
            else { frac = (local % a.Dur) / a.Dur; }
            string basev = Cur(ov, a.Target, a.Attr); string val;
            if (a.Kind == "set") val = a.To;
            else if (a.Kind == "animateMotion") { val = Motion(a, frac); if (val == null) return; val = (basev == null ? "" : basev + " ") + val; Put(ov, a.Target, "transform", val); return; }
            else
            {
                val = ValueAt(a, frac, basev);
                if (val == null) return;
                if (a.Kind == "animateTransform") val = a.Type + "(" + val + ")";
                if (a.Sum && basev != null) val = a.Kind == "animateTransform" ? basev + " " + val : AddVals(basev, val);
            }
            Put(ov, a.Target, a.Attr, val);
        }

        static string Motion(SvgAnim a, double frac)
        {
            List<PointF> pts = new List<PointF>();
            if (a.Path != null)
            {
                using (GraphicsPath gp = SvgPathData.Build(a.Path)) { gp.Flatten(null, 0.1f); pts.AddRange(gp.PathPoints); }
            }
            else if (a.From != null && a.To != null) { float[] f = SvgUtil.Numbers(a.From), t = SvgUtil.Numbers(a.To); if (f.Length > 1 && t.Length > 1) { pts.Add(new PointF(f[0], f[1])); pts.Add(new PointF(t[0], t[1])); } }
            else if (a.Values != null) foreach (string s in a.Values) { float[] f = SvgUtil.Numbers(s); if (f.Length > 1) pts.Add(new PointF(f[0], f[1])); }
            if (pts.Count < 2) return pts.Count == 1 ? "translate(" + pts[0].X.ToString(SvgUtil.Inv) + "," + pts[0].Y.ToString(SvgUtil.Inv) + ")" : null;
            double total = 0; double[] cum = new double[pts.Count];
            for (int i = 1; i < pts.Count; i++) { total += Math.Sqrt(Math.Pow(pts[i].X - pts[i - 1].X, 2) + Math.Pow(pts[i].Y - pts[i - 1].Y, 2)); cum[i] = total; }
            double target = total * frac; int k = 1; while (k < pts.Count - 1 && cum[k] < target) k++;
            double seg = cum[k] - cum[k - 1]; double u = seg > 0 ? (target - cum[k - 1]) / seg : 0;
            double x = pts[k - 1].X + (pts[k].X - pts[k - 1].X) * u, y = pts[k - 1].Y + (pts[k].Y - pts[k - 1].Y) * u;
            string r = "translate(" + x.ToString(SvgUtil.Inv) + "," + y.ToString(SvgUtil.Inv) + ")";
            if (a.Rotate == "auto" || a.Rotate == "auto-reverse")
            {
                double ang = Math.Atan2(pts[k].Y - pts[k - 1].Y, pts[k].X - pts[k - 1].X) * 180 / Math.PI + (a.Rotate == "auto-reverse" ? 180 : 0);
                r += " rotate(" + ang.ToString(SvgUtil.Inv) + ")";
            }
            else if (a.Rotate != null) { double d; if (SvgUtil.TryNum(a.Rotate, out d)) r += " rotate(" + d.ToString(SvgUtil.Inv) + ")"; }
            return r;
        }

        static string ValueAt(SvgAnim a, double frac, string basev)
        {
            List<string> v = new List<string>();
            if (a.Values != null && a.Values.Length > 0) v.AddRange(a.Values);
            else if (a.To != null) { v.Add(a.From != null ? a.From : (basev ?? (a.Kind == "animateTransform" ? DefaultTransformVal(a.Type) : "0"))); v.Add(a.To); }
            else if (a.By != null) { string f = a.From != null ? a.From : (basev ?? (a.Kind == "animateTransform" ? DefaultTransformVal(a.Type) : "0")); v.Add(f); v.Add(AddVals(f, a.By)); }
            else return null;
            int n = v.Count; if (n == 1) return v[0];
            double[] kt = a.KeyTimes != null && a.KeyTimes.Length == n ? a.KeyTimes : null;
            double p = frac * (n - 1); int i; double f2;
            if (kt != null) { i = 0; while (i < n - 2 && frac >= kt[i + 1]) i++; double span = kt[i + 1] - kt[i]; f2 = span > 0 ? (frac - kt[i]) / span : 0; }
            else { i = (int)Math.Floor(p); if (i >= n - 1) i = n - 2; f2 = p - i; }
            if (a.CalcMode == "discrete") return (kt != null ? (frac >= kt[n - 1] ? v[n - 1] : v[i]) : v[Math.Min(n - 1, (int)Math.Floor(frac * n))]);
            f2 = Math.Max(0, Math.Min(1, f2));
            if (a.CalcMode == "spline" && a.KeySplines != null && a.KeySplines.Length >= (i + 1) * 4)
                f2 = Bezier(a.KeySplines[i * 4], a.KeySplines[i * 4 + 1], a.KeySplines[i * 4 + 2], a.KeySplines[i * 4 + 3], f2);
            return Interp(v[i], v[i + 1], f2);
        }
        static string DefaultTransformVal(string type) { return type == "scale" ? "1" : "0"; }

        // ---------- CSS animations
        void EvalCss(SvgCssAnim a, double t, Dictionary<SvgElement, Dictionary<string, string>> ov)
        {
            double local = t - a.Delay; double iter;
            if (local < 0) { if (a.Fill == "backwards" || a.Fill == "both") iter = 0; else return; }
            else
            {
                iter = local / a.Dur;
                if (!double.IsInfinity(a.Count) && iter >= a.Count) { if (a.Fill == "forwards" || a.Fill == "both") iter = a.Count; else return; }
            }
            double fl = Math.Floor(iter); double p = iter - fl; int itIdx = (int)fl;
            if (!double.IsInfinity(a.Count) && iter >= a.Count) { p = 1; itIdx = (int)Math.Ceiling(a.Count) - 1; if (a.Count == Math.Floor(a.Count) && a.Count > 0) { } }
            bool rev = a.Direction == "reverse" || (a.Direction == "alternate" && (itIdx % 2 == 1)) || (a.Direction == "alternate-reverse" && (itIdx % 2 == 0));
            if (rev) p = 1 - p;
            HashSet<string> props = new HashSet<string>();
            foreach (SvgKeyframe k in a.Frames) foreach (string n in k.Props.Keys) if (n != "animation-timing-function") props.Add(n);
            foreach (string name in props)
            {
                SvgKeyframe lo = null, hi = null;
                foreach (SvgKeyframe k in a.Frames) if (k.Props.ContainsKey(name)) { if (k.Offset <= p) lo = k; if (k.Offset >= p && hi == null) hi = k; }
                string basev = a.Target.GetAttribute(name);
                string lv = lo != null ? lo.Props[name] : basev, hv = hi != null ? hi.Props[name] : basev;
                if (lv == null || hv == null) { string x = lv ?? hv; if (x != null) Put(ov, a.Target, name, x); continue; }
                double lo0 = lo != null ? lo.Offset : 0, hi0 = hi != null ? hi.Offset : 1;
                double f = hi0 > lo0 ? (p - lo0) / (hi0 - lo0) : 1;
                string tf = lo != null && lo.Props.ContainsKey("animation-timing-function") ? lo.Props["animation-timing-function"] : a.Timing;
                f = Ease(tf, f);
                Put(ov, a.Target, name, Interp(lv, hv, f));
            }
        }

        public static double Ease(string tf, double x)
        {
            tf = tf.Trim().ToLowerInvariant(); if (x <= 0) return 0; if (x >= 1) return 1;
            switch (tf)
            {
                case "linear": return x;
                case "ease": return Bezier(0.25, 0.1, 0.25, 1, x);
                case "ease-in": return Bezier(0.42, 0, 1, 1, x);
                case "ease-out": return Bezier(0, 0, 0.58, 1, x);
                case "ease-in-out": return Bezier(0.42, 0, 0.58, 1, x);
                case "step-start": return 1;
                case "step-end": return 0;
            }
            if (tf.StartsWith("cubic-bezier")) { float[] n = SvgUtil.Numbers(tf); if (n.Length >= 4) return Bezier(n[0], n[1], n[2], n[3], x); }
            if (tf.StartsWith("steps")) { float[] n = SvgUtil.Numbers(tf); if (n.Length >= 1 && n[0] >= 1) { bool start = tf.Contains("start"); double s = Math.Floor(x * n[0]) + (start ? 1 : 0); return Math.Min(1, s / n[0]); } }
            return x;
        }

        public static double Bezier(double x1, double y1, double x2, double y2, double x)
        {
            double lo = 0, hi = 1, s = x;
            for (int i = 0; i < 30; i++)
            {
                double cx = 3 * x1 * s * (1 - s) * (1 - s) + 3 * x2 * s * s * (1 - s) + s * s * s;
                if (Math.Abs(cx - x) < 1e-6) break; if (cx < x) lo = s; else hi = s; s = (lo + hi) / 2;
            }
            return 3 * y1 * s * (1 - s) * (1 - s) + 3 * y2 * s * s * (1 - s) + s * s * s;
        }

        // ---------- value interpolation
        static string NumTemplate(string s) { return SvgUtil.NumRe.Replace(s, "#"); }

        public static string Interp(string a, string b, double f)
        {
            if (a == b) return a;
            Color ca, cb;
            if (SvgUtil.TryColor(a, out ca) && SvgUtil.TryColor(b, out cb))
            {
                Func<int, int, int> l = delegate(int x, int y) { return (int)Math.Round(x + (y - x) * f); };
                return "#" + l(ca.R, cb.R).ToString("x2") + l(ca.G, cb.G).ToString("x2") + l(ca.B, cb.B).ToString("x2") + l(ca.A, cb.A).ToString("x2");
            }
            if (NumTemplate(a) == NumTemplate(b))
            {
                MatchCollection ma = SvgUtil.NumRe.Matches(a), mb = SvgUtil.NumRe.Matches(b); int k = 0;
                return SvgUtil.NumRe.Replace(a, delegate(Match m)
                {
                    double x = double.Parse(m.Value, SvgUtil.Inv), y = double.Parse(mb[k++].Value, SvgUtil.Inv);
                    return (x + (y - x) * f).ToString("0.######", SvgUtil.Inv);
                });
            }
            return f < 0.5 ? a : b;
        }

        static string AddVals(string a, string b)
        {
            if (NumTemplate(a) != NumTemplate(b)) return b; MatchCollection mb = SvgUtil.NumRe.Matches(b); int k = 0;
            return SvgUtil.NumRe.Replace(a, delegate(Match m) { return (double.Parse(m.Value, SvgUtil.Inv) + double.Parse(mb[k++].Value, SvgUtil.Inv)).ToString("0.######", SvgUtil.Inv); });
        }
    }

    internal static class SvgExt
    {
        public static string[] Select2(this string[] a) { string[] r = new string[a.Length]; for (int i = 0; i < a.Length; i++) r[i] = a[i].Trim(); return r; }
    }

    // ------------------------------------------------------------------ path data
    internal static class SvgPathData
    {
        struct Seg { public char T; public float X1, Y1, X2, Y2, X, Y; }
        static readonly Dictionary<string, Seg[]> cache = new Dictionary<string, Seg[]>();

        public static GraphicsPath Build(string d) { return Build(d, false); }
        public static GraphicsPath Build(string d, bool evenOdd)
        {
            Seg[] segs; lock (cache) { if (!cache.TryGetValue(d, out segs)) { segs = Parse(d); if (cache.Count > 512) cache.Clear(); cache[d] = segs; } }
            GraphicsPath gp = new GraphicsPath(evenOdd ? FillMode.Alternate : FillMode.Winding);
            PointF cur = PointF.Empty;
            foreach (Seg s in segs)
            {
                switch (s.T)
                {
                    case 'M': gp.StartFigure(); cur = new PointF(s.X, s.Y); break;
                    case 'L': gp.AddLine(cur, new PointF(s.X, s.Y)); cur = new PointF(s.X, s.Y); break;
                    case 'C': gp.AddBezier(cur, new PointF(s.X1, s.Y1), new PointF(s.X2, s.Y2), new PointF(s.X, s.Y)); cur = new PointF(s.X, s.Y); break;
                    case 'Z': gp.CloseFigure(); cur = new PointF(s.X, s.Y); break;
                }
            }
            return gp;
        }

        static void SkipWs(string d, ref int i) { while (i < d.Length && (char.IsWhiteSpace(d[i]) || d[i] == ',')) i++; }
        static bool Num(string d, ref int i, out float v)
        {
            SkipWs(d, ref i); int st = i; v = 0;
            if (i < d.Length && (d[i] == '+' || d[i] == '-')) i++;
            bool dig = false; while (i < d.Length && char.IsDigit(d[i])) { i++; dig = true; }
            if (i < d.Length && d[i] == '.') { i++; while (i < d.Length && char.IsDigit(d[i])) { i++; dig = true; } }
            if (!dig) { i = st; return false; }
            if (i < d.Length && (d[i] == 'e' || d[i] == 'E') && i + 1 < d.Length && (char.IsDigit(d[i + 1]) || ((d[i + 1] == '-' || d[i + 1] == '+') && i + 2 < d.Length && char.IsDigit(d[i + 2]))))
            { i += 2; while (i < d.Length && char.IsDigit(d[i])) i++; }
            v = (float)double.Parse(d.Substring(st, i - st), SvgUtil.Inv); return true;
        }
        static bool Flag(string d, ref int i, out bool v)
        {
            SkipWs(d, ref i); v = false; if (i < d.Length && (d[i] == '0' || d[i] == '1')) { v = d[i] == '1'; i++; return true; } return false;
        }

        static Seg[] Parse(string d)
        {
            List<Seg> L = new List<Seg>(); int i = 0; char cmd = ' ';
            float cx = 0, cy = 0, sx = 0, sy = 0, lx = 0, ly = 0; char prev = ' '; bool needM = false;
            while (true)
            {
                SkipWs(d, ref i); if (i >= d.Length) break;
                char c = d[i];
                if (char.IsLetter(c)) { cmd = c; i++; if (cmd == 'Z' || cmd == 'z') { Seg z = new Seg(); z.T = 'Z'; z.X = sx; z.Y = sy; L.Add(z); cx = sx; cy = sy; prev = 'Z'; needM = true; continue; } }
                else if (cmd == ' ') break;
                bool rel = char.IsLower(cmd); char u = char.ToUpper(cmd); float ox = rel ? cx : 0, oy = rel ? cy : 0;
                if (needM && u != 'M') { Seg m0 = new Seg(); m0.T = 'M'; m0.X = cx; m0.Y = cy; L.Add(m0); needM = false; }
                float a, b, e, f, g, h; bool fa, fs;
                switch (u)
                {
                    case 'M':
                        if (!Num(d, ref i, out a) || !Num(d, ref i, out b)) return L.ToArray();
                        { Seg s = new Seg(); s.T = 'M'; s.X = a + ox; s.Y = b + oy; L.Add(s); cx = sx = s.X; cy = sy = s.Y; }
                        cmd = rel ? 'l' : 'L'; prev = 'M'; needM = false; break;
                    case 'L':
                        if (!Num(d, ref i, out a) || !Num(d, ref i, out b)) return L.ToArray();
                        { Seg s = new Seg(); s.T = 'L'; s.X = a + ox; s.Y = b + oy; L.Add(s); cx = s.X; cy = s.Y; } prev = 'L'; break;
                    case 'H':
                        if (!Num(d, ref i, out a)) return L.ToArray();
                        { Seg s = new Seg(); s.T = 'L'; s.X = a + ox; s.Y = cy; L.Add(s); cx = s.X; } prev = 'L'; break;
                    case 'V':
                        if (!Num(d, ref i, out a)) return L.ToArray();
                        { Seg s = new Seg(); s.T = 'L'; s.X = cx; s.Y = a + oy; L.Add(s); cy = s.Y; } prev = 'L'; break;
                    case 'C':
                    case 'S':
                        {
                            float x1, y1;
                            if (u == 'C') { if (!Num(d, ref i, out a) || !Num(d, ref i, out b)) return L.ToArray(); x1 = a + ox; y1 = b + oy; }
                            else { if (prev == 'C') { x1 = 2 * cx - lx; y1 = 2 * cy - ly; } else { x1 = cx; y1 = cy; } }
                            if (!Num(d, ref i, out e) || !Num(d, ref i, out f) || !Num(d, ref i, out g) || !Num(d, ref i, out h)) return L.ToArray();
                            Seg s = new Seg(); s.T = 'C'; s.X1 = x1; s.Y1 = y1; s.X2 = e + ox; s.Y2 = f + oy; s.X = g + ox; s.Y = h + oy; L.Add(s);
                            lx = s.X2; ly = s.Y2; cx = s.X; cy = s.Y; prev = 'C'; break;
                        }
                    case 'Q':
                    case 'T':
                        {
                            float qx, qy;
                            if (u == 'Q') { if (!Num(d, ref i, out a) || !Num(d, ref i, out b)) return L.ToArray(); qx = a + ox; qy = b + oy; }
                            else { if (prev == 'Q') { qx = 2 * cx - lx; qy = 2 * cy - ly; } else { qx = cx; qy = cy; } }
                            if (!Num(d, ref i, out e) || !Num(d, ref i, out f)) return L.ToArray();
                            float ex = e + ox, ey = f + oy; Seg s = new Seg(); s.T = 'C';
                            s.X1 = cx + 2f / 3f * (qx - cx); s.Y1 = cy + 2f / 3f * (qy - cy); s.X2 = ex + 2f / 3f * (qx - ex); s.Y2 = ey + 2f / 3f * (qy - ey); s.X = ex; s.Y = ey; L.Add(s);
                            lx = qx; ly = qy; cx = ex; cy = ey; prev = 'Q'; break;
                        }
                    case 'A':
                        {
                            float rx, ry, rot;
                            if (!Num(d, ref i, out rx) || !Num(d, ref i, out ry) || !Num(d, ref i, out rot) || !Flag(d, ref i, out fa) || !Flag(d, ref i, out fs) || !Num(d, ref i, out e) || !Num(d, ref i, out f)) return L.ToArray();
                            Arc(L, cx, cy, rx, ry, rot, fa, fs, e + ox, f + oy); cx = e + ox; cy = f + oy; prev = 'A'; break;
                        }
                    default: return L.ToArray();
                }
            }
            return L.ToArray();
        }

        static void Arc(List<Seg> L, float x0, float y0, float rx, float ry, float rotDeg, bool fa, bool fs, float x, float y)
        {
            if (x0 == x && y0 == y) return;
            rx = Math.Abs(rx); ry = Math.Abs(ry);
            if (rx == 0 || ry == 0) { Seg l = new Seg(); l.T = 'L'; l.X = x; l.Y = y; L.Add(l); return; }
            double phi = rotDeg * Math.PI / 180, cp = Math.Cos(phi), sp = Math.Sin(phi);
            double dx = (x0 - x) / 2.0, dy = (y0 - y) / 2.0;
            double x1p = cp * dx + sp * dy, y1p = -sp * dx + cp * dy;
            double lam = x1p * x1p / (rx * (double)rx) + y1p * y1p / (ry * (double)ry);
            if (lam > 1) { double s = Math.Sqrt(lam); rx = (float)(rx * s); ry = (float)(ry * s); }
            double num = rx * rx * (double)ry * ry - rx * rx * (double)y1p * y1p - ry * ry * (double)x1p * x1p;
            double den = rx * rx * (double)y1p * y1p + ry * ry * (double)x1p * x1p;
            double co = den == 0 ? 0 : Math.Sqrt(Math.Max(0, num / den)); if (fa == fs) co = -co;
            double cxp = co * rx * y1p / ry, cyp = -co * ry * x1p / rx;
            double cx = cp * cxp - sp * cyp + (x0 + x) / 2.0, cy = sp * cxp + cp * cyp + (y0 + y) / 2.0;
            double th1 = Math.Atan2((y1p - cyp) / ry, (x1p - cxp) / rx);
            double th2 = Math.Atan2((-y1p - cyp) / ry, (-x1p - cxp) / rx);
            double dth = th2 - th1;
            if (fs && dth < 0) dth += 2 * Math.PI; else if (!fs && dth > 0) dth -= 2 * Math.PI;
            int n = (int)Math.Ceiling(Math.Abs(dth) / (Math.PI / 2) - 1e-9); if (n < 1) n = 1;
            double step = dth / n, t = 4.0 / 3.0 * Math.Tan(step / 4);
            double a = th1;
            for (int k = 0; k < n; k++)
            {
                double c1 = Math.Cos(a), s1 = Math.Sin(a), c2 = Math.Cos(a + step), s2 = Math.Sin(a + step);
                double e1x = c1 - t * s1, e1y = s1 + t * c1, e2x = c2 + t * s2, e2y = s2 - t * c2;
                Seg s = new Seg(); s.T = 'C';
                s.X1 = (float)(cp * rx * e1x - sp * ry * e1y + cx); s.Y1 = (float)(sp * rx * e1x + cp * ry * e1y + cy);
                s.X2 = (float)(cp * rx * e2x - sp * ry * e2y + cx); s.Y2 = (float)(sp * rx * e2x + cp * ry * e2y + cy);
                if (k == n - 1) { s.X = x; s.Y = y; } else { s.X = (float)(cp * rx * c2 - sp * ry * s2 + cx); s.Y = (float)(sp * rx * c2 + cp * ry * s2 + cy); }
                L.Add(s); a += step;
            }
        }
    }

    internal sealed class SvgSt { public SvgSt P; public SvgElement E; }
    internal sealed class SvgPaint : IDisposable
    {
        public Brush B; public bool HasPad; public Color Pad; public Bitmap Tile;
        public void Dispose() { if (B != null) B.Dispose(); if (Tile != null) Tile.Dispose(); }
    }

    // ------------------------------------------------------------------ renderer
    internal sealed class SvgRenderer
    {
        readonly Svg doc; Graphics g; readonly int pw, ph;
        readonly Dictionary<SvgElement, Dictionary<string, string>> ov;
        float vpw, vph; int depth; float extraOpacity = 1;
        readonly HashSet<SvgElement> active = new HashSet<SvgElement>();
        readonly Dictionary<string, FontFamily> fonts = new Dictionary<string, FontFamily>();
        static readonly Regex VarRe = new Regex(@"var\(\s*(--[\w-]+)\s*(?:,\s*([^)]*))?\)", RegexOptions.Compiled);
        static readonly Regex TfRe = new Regex(@"([a-zA-Z]+)\s*\(([^)]*)\)", RegexOptions.Compiled);
        static readonly HashSet<string> Inh = new HashSet<string>(new string[] { "fill", "fill-opacity", "fill-rule", "stroke", "stroke-width", "stroke-opacity", "stroke-linecap", "stroke-linejoin", "stroke-miterlimit", "stroke-dasharray", "stroke-dashoffset", "color", "font-family", "font-size", "font-weight", "font-style", "text-anchor", "visibility", "clip-rule", "letter-spacing" });
        static readonly HashSet<string> NoRender = new HashSet<string>(new string[] { "defs", "clipPath", "mask", "marker", "pattern", "linearGradient", "radialGradient", "filter", "symbol", "style", "title", "desc", "metadata", "script", "animate", "set", "animateTransform", "animateMotion", "foreignObject", "#text", "stop", "font", "glyph" });

        public SvgRenderer(Svg d, Graphics graphics, int canvasW, int canvasH, Dictionary<SvgElement, Dictionary<string, string>> overrides)
        { doc = d; g = graphics; pw = canvasW; ph = canvasH; ov = overrides; vpw = (float)d.ViewBox.Width; vph = (float)d.ViewBox.Height; }

        public static void Setup(Graphics gr)
        {
            gr.SmoothingMode = SmoothingMode.AntiAlias; gr.CompositingQuality = CompositingQuality.HighQuality;
            gr.InterpolationMode = InterpolationMode.HighQualityBicubic; gr.PixelOffsetMode = PixelOffsetMode.Half;
            gr.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias; gr.CompositingMode = CompositingMode.SourceOver;
        }

        // ---------------- properties
        string Raw(SvgElement e, string n)
        {
            Dictionary<string, string> d; string v;
            if (ov != null && ov.TryGetValue(e, out d) && d.TryGetValue(n, out v)) return v;
            return e.GetAttribute(n);
        }
        string Val(SvgElement e, string n)
        {
            string v = Raw(e, n);
            if (v != null && v.IndexOf("var(", StringComparison.Ordinal) >= 0)
                v = VarRe.Replace(v, delegate(Match m)
                {
                    for (SvgElement x = e; x != null; x = x.Parent) { string c; if (x.Style.TryGetValue(m.Groups[1].Value, out c)) return c.Trim(); }
                    return m.Groups[2].Success ? m.Groups[2].Value.Trim() : "";
                });
            return v;
        }
        string P(SvgSt s, string n)
        {
            bool inh = Inh.Contains(n);
            for (SvgSt x = s; x != null; x = x.P)
            {
                string v = Val(x.E, n);
                if (v != null) { v = v.Trim(); if (v != "inherit") return v; }
                else if (!inh) break;
            }
            return null;
        }
        double FontSize(SvgSt s)
        {
            if (s == null) return 16;
            string v = Val(s.E, "font-size"); if (v == null || v.Trim() == "inherit") return FontSize(s.P);
            double par = FontSize(s.P); v = v.Trim().ToLowerInvariant();
            switch (v)
            {
                case "medium": return 16; case "small": return 13; case "large": return 18; case "x-large": return 24; case "xx-large": return 32; case "x-small": return 10; case "xx-small": return 9;
                case "larger": return par * 1.2; case "smaller": return par / 1.2;
            }
            return SvgUtil.Length(v, par, par, 16);
        }
        double Len(SvgSt s, string attr, double refSize, double def) { return SvgUtil.Length(Val(s.E, attr), refSize, FontSize(s), def); }
        double LenX(SvgSt s, string a, double def) { return Len(s, a, vpw, def); }
        double LenY(SvgSt s, string a, double def) { return Len(s, a, vph, def); }
        double LenR(SvgSt s, string a, double def) { return Len(s, a, Math.Sqrt((vpw * vpw + vph * vph) / 2), def); }
        double Op(SvgSt s, string n) { string v = P(s, n); if (v == null) return 1; v = v.Trim(); double d; bool pc = v.EndsWith("%"); if (pc) v = v.TrimEnd('%'); if (!SvgUtil.TryNum(v, out d)) return 1; if (pc) d /= 100; return Math.Max(0, Math.Min(1, d)); }
        double ElOpacity(SvgSt s) { string v = Val(s.E, "opacity"); if (v == null) return 1; v = v.Trim(); double d; bool pc = v.EndsWith("%"); if (pc) v = v.TrimEnd('%'); if (!SvgUtil.TryNum(v, out d)) return 1; if (pc) d /= 100; return Math.Max(0, Math.Min(1, d)); }

        // ---------------- transforms
        public static Matrix ParseTransform(string t)
        {
            Matrix m = new Matrix(); if (t == null) return m;
            foreach (Match mt in TfRe.Matches(t))
            {
                string fn = mt.Groups[1].Value.ToLowerInvariant(), args = mt.Groups[2].Value; float[] a = SvgUtil.Numbers(args);
                string la = args.ToLowerInvariant();
                Func<float, float> ang = delegate(float v) { if (la.Contains("grad")) return v * 0.9f; if (la.Contains("rad")) return (float)(v * 180 / Math.PI); if (la.Contains("turn")) return v * 360; return v; };
                Matrix f = null;
                switch (fn)
                {
                    case "matrix": if (a.Length >= 6) f = new Matrix(a[0], a[1], a[2], a[3], a[4], a[5]); break;
                    case "translate": if (a.Length >= 1) { f = new Matrix(); f.Translate(a[0], a.Length > 1 ? a[1] : 0); } break;
                    case "translatex": if (a.Length >= 1) { f = new Matrix(); f.Translate(a[0], 0); } break;
                    case "translatey": if (a.Length >= 1) { f = new Matrix(); f.Translate(0, a[0]); } break;
                    case "scale": if (a.Length >= 1) { f = new Matrix(); f.Scale(a[0], a.Length > 1 ? a[1] : a[0]); } break;
                    case "scalex": if (a.Length >= 1) { f = new Matrix(); f.Scale(a[0], 1); } break;
                    case "scaley": if (a.Length >= 1) { f = new Matrix(); f.Scale(1, a[0]); } break;
                    case "rotate":
                        if (a.Length >= 1) { f = new Matrix(); if (a.Length >= 3) f.RotateAt(ang(a[0]), new PointF(a[1], a[2])); else f.Rotate(ang(a[0])); }
                        break;
                    case "skewx": if (a.Length >= 1) f = new Matrix(1, 0, (float)Math.Tan(ang(a[0]) * Math.PI / 180), 1, 0, 0); break;
                    case "skewy": if (a.Length >= 1) f = new Matrix(1, (float)Math.Tan(ang(a[0]) * Math.PI / 180), 0, 1, 0, 0); break;
                }
                if (f != null) { m.Multiply(f, MatrixOrder.Prepend); f.Dispose(); }
            }
            return m;
        }

        Matrix ElementMatrix(SvgSt s)
        {
            string tr = Val(s.E, "transform"); if (tr == null || tr.Trim() == "none" || tr.Trim().Length == 0) return null;
            Matrix m = ParseTransform(tr);
            string to = Val(s.E, "transform-origin");
            if (to != null && !m.IsIdentity)
            {
                RectangleF box; string tb = Val(s.E, "transform-box");
                RectangleF? bb = (tb == "fill-box" || tb == "stroke-box" || tb == "border-box") ? BBox(s) : null;
                box = bb.HasValue ? bb.Value : doc.ViewBox;
                string[] tk = to.Trim().Split(new char[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
                Func<string, float, bool, float> pos = delegate(string t, float size, bool horiz)
                {
                    t = t.ToLowerInvariant();
                    if (t == "center") return size / 2; if (t == "left" || t == "top") return 0; if (t == "right" || t == "bottom") return size;
                    return (float)SvgUtil.Length(t, size, FontSize(s), 0);
                };
                string t0 = tk.Length > 0 ? tk[0] : "center", t1 = tk.Length > 1 ? tk[1] : (t0 == "top" || t0 == "bottom" ? "center" : "center");
                if (t0 == "top" || t0 == "bottom") { string sw = t0; t0 = t1; t1 = sw; }
                float ox = box.X + pos(t0, box.Width, true), oy = box.Y + pos(t1, box.Height, false);
                Matrix full = new Matrix(); full.Translate(-ox, -oy); full.Multiply(m, MatrixOrder.Append); full.Translate(ox, oy, MatrixOrder.Append);
                m.Dispose(); return full;
            }
            return m;
        }

        // ---------------- document traversal
        public void RenderDocument(Matrix baseMatrix)
        {
            g.Transform = baseMatrix; SvgSt root = new SvgSt(); root.E = doc.Root;
            RenderChildren(root);
        }

        void RenderChildren(SvgSt s)
        {
            foreach (SvgElement c in s.E.Children) { SvgSt cs = new SvgSt(); cs.P = s; cs.E = c; RenderElement(cs); }
        }

        void RenderElement(SvgSt s)
        {
            SvgElement e = s.E; if (NoRender.Contains(e.Name)) return;
            string disp = Val(e, "display"); if (disp != null && disp.Trim() == "none") return;
            if (depth > 48) return; depth++;
            try
            {
                switch (e.Name)
                {
                    case "g": case "a": WithEffects(s, delegate() { RenderChildren(s); }, false); break;
                    case "switch": WithEffects(s, delegate() { foreach (SvgElement c in e.Children) { if (c.Name == "#text") continue; SvgSt cs = new SvgSt(); cs.P = s; cs.E = c; RenderElement(cs); break; } }, false); break;
                    case "svg": WithEffects(s, delegate() { NestedSvg(s, e, 0, 0, null, null); }, false); break;
                    case "use": RenderUse(s); break;
                    case "image": WithEffects(s, delegate() { DrawImageEl(s); }, false); break;
                    case "text": WithEffects(s, delegate() { DrawText(s); }, true); break;
                    case "rect": case "circle": case "ellipse": case "line": case "polyline": case "polygon": case "path":
                        WithEffects(s, delegate() { using (GraphicsPath gp = Geometry(s)) { if (gp != null) DrawShape(s, gp); } }, true); break;
                }
            }
            finally { depth--; }
        }

        void RenderUse(SvgSt s)
        {
            string h = Val(s.E, "href"); if (h == null || !h.StartsWith("#")) return;
            SvgElement t; if (!doc.ById.TryGetValue(h.Substring(1), out t) || active.Contains(t)) return;
            double x = LenX(s, "x", 0), y = LenY(s, "y", 0);
            active.Add(t);
            try
            {
                WithEffects(s, delegate()
                {
                    GraphicsState gs = g.Save();
                    g.TranslateTransform((float)x, (float)y, MatrixOrder.Prepend);
                    SvgSt ts = new SvgSt(); ts.P = s; ts.E = t;
                    if (t.Name == "symbol" || t.Name == "svg")
                    {
                        string uw = Val(s.E, "width"), uh = Val(s.E, "height");
                        NestedSvg(ts, t, 0, 0, uw == null ? null : (double?)LenX(s, "width", 0), uh == null ? null : (double?)LenY(s, "height", 0));
                    }
                    else RenderElement(ts);
                    g.Restore(gs);
                }, false);
            }
            finally { active.Remove(t); }
        }

        void NestedSvg(SvgSt s, SvgElement e, double dx, double dy, double? ow, double? oh)
        {
            bool isSym = e.Name == "symbol";
            double x = isSym ? 0 : LenX(s, "x", 0), y = isSym ? 0 : LenY(s, "y", 0);
            double w = ow.HasValue ? ow.Value : LenX(s, "width", vpw), h = oh.HasValue ? oh.Value : LenY(s, "height", vph);
            if (w <= 0 || h <= 0) return;
            GraphicsState gs = g.Save(); float ovw = vpw, ovh = vph;
            try
            {
                g.TranslateTransform((float)x, (float)y, MatrixOrder.Prepend);
                string ov2 = Val(e, "overflow");
                if (ov2 == null || ov2 == "hidden" || ov2 == "scroll") ClipRect(new RectangleF(0, 0, (float)w, (float)h));
                string vb = Val(e, "viewBox");
                if (vb != null)
                {
                    float[] n = SvgUtil.Numbers(vb);
                    if (n.Length == 4 && n[2] > 0 && n[3] > 0)
                    {
                        using (Matrix m = Svg.ViewportMatrix(n[0], n[1], n[2], n[3], 0, 0, (float)w, (float)h, Val(e, "preserveAspectRatio"))) MulT(g, m);
                        vpw = n[2]; vph = n[3];
                    }
                }
                else { vpw = (float)w; vph = (float)h; }
                RenderChildren(s);
            }
            finally { g.Restore(gs); vpw = ovw; vph = ovh; }
        }

        // ---------------- effects: transform, clip, mask, filter, opacity
        void WithEffects(SvgSt s, Action draw, bool leaf)
        {
            GraphicsState gs = g.Save(); float savedExtra = extraOpacity;
            try
            {
                using (Matrix m = ElementMatrix(s)) { if (m != null) MulT(g, m); }
                string clip = Val(s.E, "clip-path"), mask = Val(s.E, "mask"), filter = Val(s.E, "filter");
                if (clip != null && clip.Trim() == "none") clip = null; if (mask != null && mask.Trim() == "none") mask = null; if (filter != null && filter.Trim() == "none") filter = null;
                double op = ElOpacity(s);
                SvgElement filt = filter == null ? null : RefEl(filter), mk = mask == null ? null : RefEl(mask);
                SvgElement blurEl = null; if (filt != null) foreach (SvgElement c in filt.Children) if (c.Name == "feGaussianBlur") blurEl = c;
                bool layer = mk != null || blurEl != null || (op < 1 && !leaf);
                if (op < 1 && leaf && !layer)
                {
                    bool hasFill = (P(s, "fill") ?? "black") != "none", hasStroke = (P(s, "stroke") ?? "none") != "none" && Len(s, "stroke-width", vpw, 1) > 0;
                    if (s.E.Name == "text" || (hasFill && hasStroke)) layer = true; else extraOpacity *= (float)op;
                }
                SvgElement ce = clip == null ? null : RefEl(clip);
                if (!layer) { if (ce != null) ApplyClip(s, ce); draw(); return; }
                // layered rendering
                using (Bitmap lb = new Bitmap(pw, ph, PixelFormat.Format32bppPArgb))
                {
                    using (Graphics lg = Graphics.FromImage(lb))
                    {
                        Setup(lg); lg.Transform = g.Transform; Graphics sg = g; g = lg; float se = extraOpacity; extraOpacity = 1;
                        try { draw(); } finally { g = sg; extraOpacity = se; }
                    }
                    if (blurEl != null)
                    {
                        string sd = Val(blurEl, "stdDeviation"); float[] n = SvgUtil.Numbers(sd); float sx = n.Length > 0 ? n[0] : 0, sy = n.Length > 1 ? n[1] : sx;
                        if (Val(filt, "primitiveUnits") == "objectBoundingBox") { RectangleF? bb = BBox(s); if (bb.HasValue) { sx *= bb.Value.Width; sy *= bb.Value.Height; } }
                        float[] el = g.Transform.Elements; float scx = (float)Math.Sqrt(el[0] * el[0] + el[1] * el[1]), scy = (float)Math.Sqrt(el[2] * el[2] + el[3] * el[3]);
                        Blur(lb, sx * scx, sy * scy);
                    }
                    if (mk != null) ApplyMask(s, mk, lb);
                    GraphicsState g2 = g.Save();
                    try
                    {
                        if (ce != null) ApplyClip(s, ce);
                        g.ResetTransform(); g.InterpolationMode = InterpolationMode.NearestNeighbor; g.PixelOffsetMode = PixelOffsetMode.Half; g.SmoothingMode = SmoothingMode.None;
                        using (ImageAttributes ia = new ImageAttributes())
                        {
                            if (op < 1) { ColorMatrix cm = new ColorMatrix(); cm.Matrix33 = (float)op; ia.SetColorMatrix(cm); }
                            g.DrawImage(lb, new Rectangle(0, 0, pw, ph), 0, 0, pw, ph, GraphicsUnit.Pixel, ia);
                        }
                    }
                    finally { g.Restore(g2); }
                }
            }
            finally { g.Restore(gs); extraOpacity = savedExtra; }
        }

        SvgElement RefEl(string v)
        {
            Match m = Regex.Match(v, @"url\(\s*['""]?#([^'"")\s]+)"); if (!m.Success) return null;
            SvgElement e; return doc.ById.TryGetValue(m.Groups[1].Value, out e) ? e : null;
        }

        void ApplyClip(SvgSt s, SvgElement cp)
        {
            if (cp.Name != "clipPath") return;
            using (Region r = new Region())
            {
                r.MakeEmpty();
                bool bbUnits = Val(cp, "clipPathUnits") == "objectBoundingBox";
                RectangleF? bb = bbUnits ? BBox(s) : null; if (bbUnits && !bb.HasValue) return;
                SvgSt cs = new SvgSt(); cs.E = cp; cs.P = s;
                foreach (SvgElement c in cp.Children)
                {
                    string disp = Val(c, "display"); if (disp == "none") continue;
                    SvgSt chs = new SvgSt(); chs.E = c; chs.P = cs; GraphicsPath gp = null;
                    if (c.Name == "use")
                    {
                        string h = Val(c, "href"); SvgElement t; if (h != null && h.StartsWith("#") && doc.ById.TryGetValue(h.Substring(1), out t)) { SvgSt ts = new SvgSt(); ts.E = t; ts.P = chs; gp = Geometry(ts); if (gp != null) using (Matrix tm = ElementMatrix(ts)) { if (tm != null) gp.Transform(tm); } if (gp != null) gp.Transform(TranslateM((float)LenX(chs, "x", 0), (float)LenY(chs, "y", 0))); }
                    }
                    else gp = Geometry(chs);
                    if (gp == null) continue;
                    using (Matrix m = ElementMatrix(chs)) { if (m != null) gp.Transform(m); }
                    string rule = P(chs, "clip-rule"); gp.FillMode = rule == "evenodd" ? FillMode.Alternate : FillMode.Winding;
                    r.Union(gp); gp.Dispose();
                }
                using (Matrix cm = ElementMatrix(cs)) { if (cm != null) r.Transform(cm); }
                if (bbUnits) using (Matrix bm = new Matrix(bb.Value.Width, 0, 0, bb.Value.Height, bb.Value.X, bb.Value.Y)) r.Transform(bm);
                ClipWorld(r);
            }
        }
        // Clip given in current user space; converted to device space by hand so it behaves identically on every GDI+ implementation.
        void ClipWorld(Region r)
        {
            Matrix save = g.Transform;
            try { r.Transform(save); g.ResetTransform(); g.SetClip(r, CombineMode.Intersect); }
            finally { g.Transform = save; save.Dispose(); }
        }
        static void MulT(Graphics gr, Matrix m) { using (Matrix cur = gr.Transform) { cur.Multiply(m, MatrixOrder.Prepend); gr.Transform = cur; } }
        void ClipRect(RectangleF rc) { using (GraphicsPath p = new GraphicsPath()) { p.AddRectangle(rc); using (Region r = new Region(p)) ClipWorld(r); } }
        static Matrix TranslateM(float x, float y) { Matrix m = new Matrix(); m.Translate(x, y); return m; }

        void ApplyMask(SvgSt s, SvgElement mk, Bitmap target)
        {
            if (mk.Name != "mask") return;
            using (Bitmap mb = new Bitmap(pw, ph, PixelFormat.Format32bppPArgb))
            {
                using (Graphics mg = Graphics.FromImage(mb))
                {
                    Setup(mg); mg.Transform = g.Transform; Graphics sg = g; g = mg;
                    try
                    {
                        RectangleF? bb = BBox(s); bool bbu = (Val(mk, "maskUnits") ?? "objectBoundingBox") != "userSpaceOnUse";
                        if (bbu && bb.HasValue)
                        {
                            Func<string, double, double> f = delegate(string v, double d) { if (v == null) return d; return v.Trim().EndsWith("%") ? SvgUtil.Num(v.Trim().TrimEnd('%'), d * 100) / 100 : SvgUtil.Num(v, d); };
                            double mx = f(Val(mk, "x"), -0.1), my = f(Val(mk, "y"), -0.1), mw = f(Val(mk, "width"), 1.2), mh = f(Val(mk, "height"), 1.2);
                            ClipRect(new RectangleF((float)(bb.Value.X + mx * bb.Value.Width), (float)(bb.Value.Y + my * bb.Value.Height), (float)(mw * bb.Value.Width), (float)(mh * bb.Value.Height)));
                        }
                        else if (!bbu)
                        {
                            SvgSt ms = new SvgSt(); ms.E = mk; ms.P = s;
                            ClipRect(new RectangleF((float)LenX(ms, "x", -vpw * 0.1), (float)LenY(ms, "y", -vph * 0.1), (float)LenX(ms, "width", vpw * 1.2), (float)LenY(ms, "height", vph * 1.2)));
                        }
                        if (Val(mk, "maskContentUnits") == "objectBoundingBox" && bb.HasValue) { g.TranslateTransform(bb.Value.X, bb.Value.Y, MatrixOrder.Prepend); g.ScaleTransform(bb.Value.Width, bb.Value.Height, MatrixOrder.Prepend); }
                        SvgSt cs = new SvgSt(); cs.E = mk; cs.P = s; RenderChildren(cs);
                    }
                    finally { g = sg; }
                }
                bool alphaOnly = (Val(mk, "mask-type") ?? "luminance") == "alpha";
                BitmapData td = target.LockBits(new Rectangle(0, 0, pw, ph), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
                BitmapData md = mb.LockBits(new Rectangle(0, 0, pw, ph), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    int n = pw * ph; int[] t = new int[n], m = new int[n];
                    Marshal.Copy(td.Scan0, t, 0, n); Marshal.Copy(md.Scan0, m, 0, n);
                    for (int i = 0; i < n; i++)
                    {
                        uint mp = (uint)m[i]; int k;
                        if (alphaOnly) k = (int)(mp >> 24);
                        else k = (int)((0.2125 * ((mp >> 16) & 255) + 0.7154 * ((mp >> 8) & 255) + 0.0721 * (mp & 255)));
                        uint tp = (uint)t[i]; if (k >= 255) continue;
                        uint a = ((tp >> 24) * (uint)k + 127) / 255, r = (((tp >> 16) & 255) * (uint)k + 127) / 255, gg = (((tp >> 8) & 255) * (uint)k + 127) / 255, b = ((tp & 255) * (uint)k + 127) / 255;
                        t[i] = (int)((a << 24) | (r << 16) | (gg << 8) | b);
                    }
                    Marshal.Copy(t, 0, td.Scan0, n);
                }
                finally { target.UnlockBits(td); mb.UnlockBits(md); }
            }
        }

        static void Blur(Bitmap bmp, float sx, float sy)
        {
            int w = bmp.Width, h = bmp.Height;
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
            try
            {
                byte[] a = new byte[w * h * 4], b = new byte[w * h * 4]; Marshal.Copy(bd.Scan0, a, 0, a.Length);
                for (int pass = 0; pass < 3; pass++)
                {
                    int rx = BoxR(sx), ry = BoxR(sy);
                    if (rx > 0) { BoxPass(a, b, w, h, rx, true); byte[] t = a; a = b; b = t; }
                    if (ry > 0) { BoxPass(a, b, w, h, ry, false); byte[] t = a; a = b; b = t; }
                }
                Marshal.Copy(a, 0, bd.Scan0, a.Length);
            }
            finally { bmp.UnlockBits(bd); }
        }
        static int BoxR(float sigma) { if (sigma < 0.3f) return 0; return Math.Max(1, (int)Math.Round((Math.Sqrt(12 * sigma * sigma / 3 + 1) - 1) / 2)); }
        static void BoxPass(byte[] src, byte[] dst, int w, int h, int r, bool horiz)
        {
            int len = horiz ? w : h, lines = horiz ? h : w, step = horiz ? 4 : w * 4, lstep = horiz ? w * 4 : 4; int div = 2 * r + 1;
            for (int l = 0; l < lines; l++)
            {
                int bse = l * lstep;
                for (int c = 0; c < 4; c++)
                {
                    int sum = 0;
                    for (int i = -r; i <= r; i++) { int k = Math.Min(len - 1, Math.Max(0, i)); sum += 0; }
                    // edge handling: zero outside the image (transparent)
                    sum = 0; for (int i = 0; i <= r && i < len; i++) sum += src[bse + i * step + c];
                    for (int i = 0; i < len; i++)
                    {
                        dst[bse + i * step + c] = (byte)(sum / div);
                        int add = i + r + 1, rem = i - r;
                        if (add < len) sum += src[bse + add * step + c];
                        if (rem >= 0) sum -= src[bse + rem * step + c];
                    }
                }
            }
        }


        // ---------------- geometry
        GraphicsPath Geometry(SvgSt s)
        {
            SvgElement e = s.E; GraphicsPath gp = new GraphicsPath();
            switch (e.Name)
            {
                case "rect":
                    {
                        float x = (float)LenX(s, "x", 0), y = (float)LenY(s, "y", 0), w = (float)LenX(s, "width", 0), h = (float)LenY(s, "height", 0);
                        if (w <= 0 || h <= 0) break;
                        double rx = Val(e, "rx") == null ? -1 : LenX(s, "rx", 0), ry = Val(e, "ry") == null ? -1 : LenY(s, "ry", 0);
                        if (rx < 0 && ry < 0) rx = ry = 0; else if (rx < 0) rx = ry; else if (ry < 0) ry = rx;
                        rx = Math.Min(rx, w / 2.0); ry = Math.Min(ry, h / 2.0);
                        if (rx > 0 && ry > 0)
                        {
                            float dx = (float)(2 * rx), dy = (float)(2 * ry);
                            gp.AddArc(x, y, dx, dy, 180, 90); gp.AddArc(x + w - dx, y, dx, dy, 270, 90);
                            gp.AddArc(x + w - dx, y + h - dy, dx, dy, 0, 90); gp.AddArc(x, y + h - dy, dx, dy, 90, 90); gp.CloseFigure();
                        }
                        else gp.AddRectangle(new RectangleF(x, y, w, h));
                        return gp;
                    }
                case "circle":
                    { double r = LenR(s, "r", 0); if (r <= 0) break; gp.AddEllipse((float)(LenX(s, "cx", 0) - r), (float)(LenY(s, "cy", 0) - r), (float)(2 * r), (float)(2 * r)); return gp; }
                case "ellipse":
                    {
                        double rx = Val(e, "rx") == null ? -1 : LenX(s, "rx", 0), ry = Val(e, "ry") == null ? -1 : LenY(s, "ry", 0);
                        if (rx < 0) rx = ry; if (ry < 0) ry = rx; if (rx <= 0 || ry <= 0) break;
                        gp.AddEllipse((float)(LenX(s, "cx", 0) - rx), (float)(LenY(s, "cy", 0) - ry), (float)(2 * rx), (float)(2 * ry)); return gp;
                    }
                case "line":
                    gp.AddLine((float)LenX(s, "x1", 0), (float)LenY(s, "y1", 0), (float)LenX(s, "x2", 0), (float)LenY(s, "y2", 0)); return gp;
                case "polyline":
                case "polygon":
                    {
                        float[] n = SvgUtil.Numbers(Val(e, "points")); int c = n.Length / 2; if (c < 2) break;
                        PointF[] pts = new PointF[c]; for (int i = 0; i < c; i++) pts[i] = new PointF(n[2 * i], n[2 * i + 1]);
                        if (e.Name == "polygon") gp.AddPolygon(pts); else gp.AddLines(pts); return gp;
                    }
                case "path":
                    {
                        string d = Val(e, "d"); if (d == null) break; gp.Dispose();
                        gp = SvgPathData.Build(d, false); if (gp.PointCount < 2) break; return gp;
                    }
            }
            gp.Dispose(); return null;
        }

        RectangleF? BBox(SvgSt s)
        {
            SvgElement e = s.E;
            switch (e.Name)
            {
                case "rect": case "circle": case "ellipse": case "line": case "polyline": case "polygon": case "path":
                    using (GraphicsPath gp = Geometry(s)) { if (gp == null || gp.PointCount == 0) return null; return gp.GetBounds(); }
                case "text":
                    using (GraphicsPath gp = BuildTextPath(s)) { if (gp.PointCount == 0) return null; return gp.GetBounds(); }
                case "image":
                    return new RectangleF((float)LenX(s, "x", 0), (float)LenY(s, "y", 0), (float)LenX(s, "width", 0), (float)LenY(s, "height", 0));
                case "use":
                    {
                        string h = Val(e, "href"); SvgElement t; if (h == null || !h.StartsWith("#") || !doc.ById.TryGetValue(h.Substring(1), out t) || active.Contains(t)) return null;
                        active.Add(t);
                        try
                        {
                            SvgSt ts = new SvgSt(); ts.E = t; ts.P = s; RectangleF? b = BBoxWithMatrix(ts); if (!b.HasValue) return null;
                            return new RectangleF(b.Value.X + (float)LenX(s, "x", 0), b.Value.Y + (float)LenY(s, "y", 0), b.Value.Width, b.Value.Height);
                        }
                        finally { active.Remove(t); }
                    }
                case "g": case "a": case "svg": case "switch": case "symbol":
                    {
                        RectangleF? u = null;
                        foreach (SvgElement c in e.Children)
                        {
                            if (NoRender.Contains(c.Name) && c.Name != "symbol") continue;
                            SvgSt cs = new SvgSt(); cs.E = c; cs.P = s; RectangleF? b = BBoxWithMatrix(cs); if (!b.HasValue) continue;
                            u = u.HasValue ? RectangleF.Union(u.Value, b.Value) : b;
                        }
                        return u;
                    }
            }
            return null;
        }

        RectangleF? BBoxWithMatrix(SvgSt cs)
        {
            RectangleF? b = BBox(cs); if (!b.HasValue) return null;
            using (Matrix m = ElementMatrix(cs))
            {
                if (m == null) return b;
                PointF[] p = { new PointF(b.Value.Left, b.Value.Top), new PointF(b.Value.Right, b.Value.Top), new PointF(b.Value.Right, b.Value.Bottom), new PointF(b.Value.Left, b.Value.Bottom) };
                m.TransformPoints(p);
                float x0 = p[0].X, x1 = x0, y0 = p[0].Y, y1 = y0;
                foreach (PointF q in p) { x0 = Math.Min(x0, q.X); x1 = Math.Max(x1, q.X); y0 = Math.Min(y0, q.Y); y1 = Math.Max(y1, q.Y); }
                return new RectangleF(x0, y0, x1 - x0, y1 - y0);
            }
        }

        // ---------------- painting
        void DrawShape(SvgSt s, GraphicsPath path)
        {
            string vis = P(s, "visibility"); if (vis == "hidden" || vis == "collapse") return;
            string fill = P(s, "fill") ?? "black", stroke = P(s, "stroke") ?? "none";
            path.FillMode = P(s, "fill-rule") == "evenodd" ? FillMode.Alternate : FillMode.Winding;
            RectangleF bb = path.PointCount > 0 ? path.GetBounds() : RectangleF.Empty;
            double fo = Op(s, "fill-opacity") * extraOpacity, so = Op(s, "stroke-opacity") * extraOpacity;
            if (fill != "none" && s.E.Name != "line")
                using (SvgPaint p = GetPaint(s, fill, fo, bb))
                {
                    if (p != null)
                    {
                        if (p.HasPad) using (SolidBrush sb = new SolidBrush(p.Pad)) g.FillPath(sb, path);
                        g.FillPath(p.B, path);
                    }
                }
            if (stroke != "none")
            {
                double sw = Len(s, "stroke-width", Math.Sqrt((vpw * vpw + vph * vph) / 2), 1);
                if (sw > 0)
                    using (SvgPaint p = GetPaint(s, stroke, so, bb))
                        if (p != null) using (Pen pen = MakePen(s, p.B, sw)) g.DrawPath(pen, path);
            }
        }

        Pen MakePen(SvgSt s, Brush b, double sw)
        {
            Pen pen = new Pen(b, (float)sw);
            string cap = P(s, "stroke-linecap");
            if (cap == "round") { pen.StartCap = pen.EndCap = LineCap.Round; pen.DashCap = DashCap.Round; }
            else if (cap == "square") { pen.StartCap = pen.EndCap = LineCap.Square; pen.DashCap = DashCap.Flat; }
            else { pen.StartCap = pen.EndCap = LineCap.Flat; pen.DashCap = DashCap.Flat; }
            string join = P(s, "stroke-linejoin");
            pen.LineJoin = join == "round" ? LineJoin.Round : join == "bevel" ? LineJoin.Bevel : LineJoin.Miter;
            double ml = SvgUtil.Num(P(s, "stroke-miterlimit"), 4); pen.MiterLimit = (float)Math.Max(1, ml);
            string da = P(s, "stroke-dasharray");
            if (da != null && da != "none")
            {
                List<float> d = new List<float>(); bool bad = false, any = false;
                foreach (string t in da.Split(new char[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries))
                { double v = SvgUtil.Length(t, Math.Sqrt((vpw * vpw + vph * vph) / 2), FontSize(s), -1); if (v < 0) bad = true; if (v > 0) any = true; d.Add((float)v); }
                if (!bad && any && d.Count > 0)
                {
                    if (d.Count % 2 == 1) d.AddRange(d.ToArray());
                    float[] pat = new float[d.Count]; for (int i = 0; i < pat.Length; i++) pat[i] = (float)Math.Max(1e-3, d[i] / sw);
                    pen.DashPattern = pat;
                    pen.DashOffset = (float)(Len(s, "stroke-dashoffset", vpw, 0) / sw);
                }
            }
            return pen;
        }

        SvgPaint GetPaint(SvgSt s, string paint, double opacity, RectangleF bb)
        {
            paint = paint.Trim();
            if (paint == "none") return null;
            if (paint.StartsWith("url("))
            {
                SvgElement srv = RefEl(paint); int cp = paint.IndexOf(')'); string fb = cp >= 0 ? paint.Substring(cp + 1).Trim() : "";
                SvgPaint r = null;
                if (srv != null)
                {
                    if (srv.Name == "linearGradient" || srv.Name == "radialGradient") r = MakeGradient(s, srv, bb, opacity);
                    else if (srv.Name == "pattern") r = MakePattern(s, srv, bb, opacity);
                    if (r != null) return r;
                    if (srv.Name != "pattern" && fb.Length == 0 && (srv.Name == "linearGradient" || srv.Name == "radialGradient")) return null;
                }
                if (fb.Length == 0 || fb == "none") return null; paint = fb;
            }
            if (paint.ToLowerInvariant() == "currentcolor") paint = P(s, "color") ?? "black";
            Color c; if (!SvgUtil.TryColor(paint, out c)) return null;
            SvgPaint sp = new SvgPaint(); sp.B = new SolidBrush(Color.FromArgb((int)Math.Round(c.A * opacity), c.R, c.G, c.B)); return sp;
        }

        SvgElement HrefEl(SvgElement e) { string h = Val(e, "href"); SvgElement t; if (h != null && h.StartsWith("#") && doc.ById.TryGetValue(h.Substring(1), out t)) return t; return null; }
        string GAttr(SvgElement g0, string n) { SvgElement x = g0; for (int i = 0; i < 16 && x != null; i++) { string v = Val(x, n); if (v != null) return v; x = HrefEl(x); } return null; }

        List<KeyValuePair<float, Color>> Stops(SvgElement gr, double opacity)
        {
            SvgElement x = gr; List<KeyValuePair<float, Color>> r = new List<KeyValuePair<float, Color>>();
            for (int i = 0; i < 16 && x != null; i++, x = HrefEl(x))
            {
                bool any = false; float last = 0;
                foreach (SvgElement st in x.Children)
                {
                    if (st.Name != "stop") continue; any = true;
                    string os = (Val(st, "offset") ?? "0").Trim(); double o; bool pc = os.EndsWith("%"); if (pc) os = os.TrimEnd('%');
                    if (!SvgUtil.TryNum(os, out o)) o = 0; if (pc) o /= 100; float of = (float)Math.Max(last, Math.Max(0, Math.Min(1, o))); last = of;
                    string cs = Val(st, "stop-color") ?? "black"; Color c;
                    if (cs.Trim().ToLowerInvariant() == "currentcolor" || !SvgUtil.TryColor(cs, out c)) c = Color.Black;
                    string so = Val(st, "stop-opacity"); double sop = so == null ? 1 : Math.Max(0, Math.Min(1, SvgUtil.Num(so, 1)));
                    r.Add(new KeyValuePair<float, Color>(of, Color.FromArgb((int)Math.Round(c.A * sop * opacity), c.R, c.G, c.B)));
                }
                if (any) return r;
            }
            return r;
        }

        SvgPaint MakeGradient(SvgSt s, SvgElement gr, RectangleF bb, double opacity)
        {
            bool linear = gr.Name == "linearGradient";
            bool bbu = (GAttr(gr, "gradientUnits") ?? "objectBoundingBox") != "userSpaceOnUse";
            if (bbu && (bb.Width <= 0 || bb.Height <= 0)) return null;
            List<KeyValuePair<float, Color>> st = Stops(gr, opacity); if (st.Count == 0) return null;
            SvgPaint sp = new SvgPaint();
            if (st.Count == 1) { sp.B = new SolidBrush(st[0].Value); return sp; }
            Color first = st[0].Value, lastc = st[st.Count - 1].Value;
            Matrix m = ParseTransform(GAttr(gr, "gradientTransform"));
            if (bbu) using (Matrix bm = new Matrix(bb.Width, 0, 0, bb.Height, bb.X, bb.Y)) m.Multiply(bm, MatrixOrder.Append);
            string spread = GAttr(gr, "spreadMethod") ?? "pad";
            Func<string, double, double, double> gl = delegate(string n, double def, double refSz)
            {
                string v = GAttr(gr, n); if (v == null) return def; v = v.Trim();
                if (bbu) { double d; if (v.EndsWith("%")) return SvgUtil.TryNum(v.TrimEnd('%'), out d) ? d / 100 : def; return SvgUtil.TryNum(v, out d) ? d : def; }
                return SvgUtil.Length(v, refSz, FontSize(s), def);
            };
            double W = vpw, H = vph, D = Math.Sqrt((vpw * vpw + vph * vph) / 2);
            try
            {
                if (linear)
                {
                    float x1 = (float)gl("x1", 0, W), y1 = (float)gl("y1", 0, H), x2 = (float)gl("x2", bbu ? 1 : W, W), y2 = (float)gl("y2", 0, H);
                    float dx = x2 - x1, dy = y2 - y1;
                    if (dx == 0 && dy == 0) { sp.B = new SolidBrush(lastc); return sp; }
                    bool pad = spread == "pad"; float K = pad ? 50 : 0, tot = 1 + 2 * K;
                    PointF a = new PointF(x1 - dx * K, y1 - dy * K), b = new PointF(x2 + dx * K, y2 + dy * K);
                    LinearGradientBrush lb = new LinearGradientBrush(a, b, first, lastc);
                    List<float> pos = new List<float>(); List<Color> col = new List<Color>();
                    if (pad) { pos.Add(0); col.Add(first); }
                    else if (st[0].Key > 0) { pos.Add(0); col.Add(first); }
                    foreach (KeyValuePair<float, Color> kv in st) { pos.Add((K + kv.Key) / tot); col.Add(kv.Value); }
                    if (pad || st[st.Count - 1].Key < 1) { pos.Add(1); col.Add(lastc); }
                    for (int i = 1; i < pos.Count; i++) if (pos[i] <= pos[i - 1]) pos[i] = Math.Min(1f, pos[i - 1] + 1e-6f);
                    pos[0] = 0; pos[pos.Count - 1] = 1;
                    ColorBlend cb = new ColorBlend(pos.Count); cb.Positions = pos.ToArray(); cb.Colors = col.ToArray(); lb.InterpolationColors = cb;
                    lb.WrapMode = spread == "reflect" ? WrapMode.TileFlipX : WrapMode.Tile;
                    lb.Transform = m; sp.B = lb; return sp;
                }
                else
                {
                    float cx = (float)gl("cx", bbu ? 0.5 : W / 2, W), cy = (float)gl("cy", bbu ? 0.5 : H / 2, H), r = (float)gl("r", bbu ? 0.5 : D / 2, D);
                    float fx = (float)gl("fx", cx, W), fy = (float)gl("fy", cy, H);
                    if (r <= 0) { sp.B = new SolidBrush(lastc); return sp; }
                    float fdx = fx - cx, fdy = fy - cy, fd = (float)Math.Sqrt(fdx * fdx + fdy * fdy);
                    if (fd > r * 0.98f) { fx = cx + fdx / fd * r * 0.98f; fy = cy + fdy / fd * r * 0.98f; }
                    using (GraphicsPath ep = new GraphicsPath())
                    {
                        ep.AddEllipse(cx - r, cy - r, 2 * r, 2 * r);
                        PathGradientBrush pg = new PathGradientBrush(ep);
                        List<float> pos = new List<float>(); List<Color> col = new List<Color>();
                        List<KeyValuePair<float, Color>> rs = new List<KeyValuePair<float, Color>>(st);
                        if (rs[rs.Count - 1].Key < 1) rs.Add(new KeyValuePair<float, Color>(1, lastc));
                        if (rs[0].Key > 0) rs.Insert(0, new KeyValuePair<float, Color>(0, first));
                        for (int i = rs.Count - 1; i >= 0; i--) { pos.Add(1 - rs[i].Key); col.Add(rs[i].Value); }
                        for (int i = 1; i < pos.Count; i++) if (pos[i] <= pos[i - 1]) pos[i] = Math.Min(1f, pos[i - 1] + 1e-6f);
                        pos[0] = 0; pos[pos.Count - 1] = 1;
                        ColorBlend cb = new ColorBlend(pos.Count); cb.Positions = pos.ToArray(); cb.Colors = col.ToArray();
                        pg.CenterColor = first; pg.SurroundColors = new Color[] { lastc };
                        pg.InterpolationColors = cb; pg.CenterPoint = new PointF(fx, fy); pg.WrapMode = WrapMode.Clamp; pg.Transform = m;
                        sp.B = pg; sp.HasPad = true; sp.Pad = lastc; return sp;
                    }
                }
            }
            finally { m.Dispose(); }
        }

        SvgPaint MakePattern(SvgSt s, SvgElement pat, RectangleF bb, double opacity)
        {
            bool bbu = (GAttr(pat, "patternUnits") ?? "objectBoundingBox") != "userSpaceOnUse";
            bool cbu = GAttr(pat, "patternContentUnits") == "objectBoundingBox";
            if ((bbu || cbu) && (bb.Width <= 0 || bb.Height <= 0)) return null;
            Func<string, double, double> gl = delegate(string n, double refSz)
            {
                string v = GAttr(pat, n); if (v == null) return 0; v = v.Trim();
                if (bbu) { double d; if (v.EndsWith("%")) return SvgUtil.TryNum(v.TrimEnd('%'), out d) ? d / 100 : 0; return SvgUtil.TryNum(v, out d) ? d : 0; }
                return SvgUtil.Length(v, refSz, 16, 0);
            };
            double x = gl("x", vpw), y = gl("y", vph), w = gl("width", vpw), h = gl("height", vph);
            if (bbu) { x = bb.X + x * bb.Width; y = bb.Y + y * bb.Height; w *= bb.Width; h *= bb.Height; }
            if (w <= 0 || h <= 0) return null;
            float[] el = g.Transform.Elements; double scx = Math.Sqrt(el[0] * el[0] + el[1] * el[1]), scy = Math.Sqrt(el[2] * el[2] + el[3] * el[3]);
            int tw = (int)Math.Max(1, Math.Min(2048, Math.Ceiling(w * scx))), th = (int)Math.Max(1, Math.Min(2048, Math.Ceiling(h * scy)));
            SvgElement contentEl = pat; for (int i = 0; i < 16 && contentEl != null && contentEl.Children.Count == 0; i++) contentEl = HrefEl(contentEl);
            if (contentEl == null) return null;
            Bitmap tile = new Bitmap(tw, th, PixelFormat.Format32bppPArgb);
            using (Graphics tg = Graphics.FromImage(tile))
            {
                Setup(tg); tg.Transform = new Matrix((float)(tw / w), 0, 0, (float)(th / h), 0, 0);
                string vb = GAttr(pat, "viewBox");
                if (vb != null) { float[] n = SvgUtil.Numbers(vb); if (n.Length == 4 && n[2] > 0 && n[3] > 0) using (Matrix vm = Svg.ViewportMatrix(n[0], n[1], n[2], n[3], 0, 0, (float)w, (float)h, GAttr(pat, "preserveAspectRatio"))) MulT(tg, vm); }
                else if (cbu) tg.ScaleTransform(bb.Width, bb.Height, MatrixOrder.Prepend);
                SvgRenderer sub = new SvgRenderer(doc, tg, tw, th, ov); sub.vpw = vpw; sub.vph = vph; sub.depth = depth + 1;
                SvgSt ps = new SvgSt(); ps.E = contentEl; ps.P = s; sub.RenderChildren(ps);
            }
            if (opacity < 1) ScaleAlpha(tile, (float)opacity);
            TextureBrush tb = new TextureBrush(tile, WrapMode.Tile);
            using (Matrix m = new Matrix())
            {
                m.Scale((float)(w / tw), (float)(h / th)); m.Translate((float)x, (float)y, MatrixOrder.Append);
                using (Matrix pt = ParseTransform(GAttr(pat, "patternTransform"))) m.Multiply(pt, MatrixOrder.Append);
                tb.Transform = m;
            }
            SvgPaint sp = new SvgPaint(); sp.B = tb; sp.Tile = tile; return sp;
        }

        static void ScaleAlpha(Bitmap b, float k)
        {
            BitmapData bd = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
            try
            {
                int n = b.Width * b.Height; int[] px = new int[n]; Marshal.Copy(bd.Scan0, px, 0, n);
                for (int i = 0; i < n; i++)
                {
                    uint p = (uint)px[i]; uint a = (uint)((p >> 24) * k), r = (uint)(((p >> 16) & 255) * k), gg = (uint)(((p >> 8) & 255) * k), bl = (uint)((p & 255) * k);
                    px[i] = (int)((a << 24) | (r << 16) | (gg << 8) | bl);
                }
                Marshal.Copy(px, 0, bd.Scan0, n);
            }
            finally { b.UnlockBits(bd); }
        }

        // ---------------- text
        sealed class TRun { public string Text; public SvgSt St; public float X, Y, W; public int Chunk; }

        FontFamily Family(string list)
        {
            if (list == null) list = "sans-serif";
            FontFamily f; if (fonts.TryGetValue(list, out f)) return f;
            foreach (string raw in list.Split(','))
            {
                string n = raw.Trim().Trim('"', '\''); string l = n.ToLowerInvariant();
                try
                {
                    if (l == "sans-serif" || l == "system-ui" || l == "ui-sans-serif") f = FontFamily.GenericSansSerif;
                    else if (l == "serif") f = FontFamily.GenericSerif;
                    else if (l == "monospace" || l == "ui-monospace") f = FontFamily.GenericMonospace;
                    else f = new FontFamily(n);
                    break;
                }
                catch { f = null; }
            }
            if (f == null) f = FontFamily.GenericSansSerif; fonts[list] = f; return f;
        }

        static FontStyle StyleOf(string weight, string style)
        {
            FontStyle fs = FontStyle.Regular; double w;
            if (weight != null) { string wl = weight.ToLowerInvariant(); if (wl == "bold" || wl == "bolder" || (SvgUtil.TryNum(wl, out w) && w >= 600)) fs |= FontStyle.Bold; }
            if (style != null && (style == "italic" || style == "oblique")) fs |= FontStyle.Italic; return fs;
        }

        GraphicsPath BuildTextPath(SvgSt s)
        {
            GraphicsPath gp = new GraphicsPath(FillMode.Winding); List<TRun> runs = new List<TRun>();
            float[] xs = SvgUtil.Numbers(Val(s.E, "x")), ys = SvgUtil.Numbers(Val(s.E, "y"));
            float cx = xs.Length > 0 ? xs[0] : 0, cy = ys.Length > 0 ? ys[0] : 0; int chunk = 0; bool lastSpace = true;
            float[] dxs = SvgUtil.Numbers(Val(s.E, "dx")), dys = SvgUtil.Numbers(Val(s.E, "dy")); if (dxs.Length > 0) cx += dxs[0]; if (dys.Length > 0) cy += dys[0];
            using (StringFormat fmt = (StringFormat)StringFormat.GenericTypographic.Clone())
            {
                fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
                CollectRuns(s, fmt, runs, ref cx, ref cy, ref chunk, ref lastSpace, true);
                if (runs.Count > 0) { TRun lr = runs[runs.Count - 1]; if (lr.Text.EndsWith(" ")) { lr.Text = lr.Text.TrimEnd(' '); lr.W = Measure(lr, fmt); } }
                // anchor per chunk
                int i = 0;
                while (i < runs.Count)
                {
                    int j = i; float total = 0; while (j < runs.Count && runs[j].Chunk == runs[i].Chunk) { total += runs[j].W; j++; }
                    string anchor = P(runs[i].St, "text-anchor"); float shift = anchor == "middle" ? -total / 2 : anchor == "end" ? -total : 0;
                    for (int k = i; k < j; k++) runs[k].X += shift; i = j;
                }
                foreach (TRun r in runs)
                {
                    if (r.Text.Length == 0) continue;
                    FontFamily ff = Family(P(r.St, "font-family")); FontStyle fs = StyleOf(P(r.St, "font-weight"), P(r.St, "font-style"));
                    if (!ff.IsStyleAvailable(fs)) fs = FontStyle.Regular; if (!ff.IsStyleAvailable(fs)) continue;
                    float size = (float)FontSize(r.St); float asc = ff.GetCellAscent(fs) / (float)ff.GetEmHeight(fs) * size;
                    gp.AddString(r.Text, ff, (int)fs, size, new PointF(r.X, r.Y - asc), fmt);
                }
            }
            return gp;
        }

        float Measure(TRun r, StringFormat fmt)
        {
            if (r.Text.Length == 0) return 0;
            FontFamily ff = Family(P(r.St, "font-family")); FontStyle fs = StyleOf(P(r.St, "font-weight"), P(r.St, "font-style"));
            if (!ff.IsStyleAvailable(fs)) fs = FontStyle.Regular; if (!ff.IsStyleAvailable(fs)) return 0;
            using (Font f = new Font(ff, (float)FontSize(r.St), fs, GraphicsUnit.Pixel))
            {
                float w = g.MeasureString(r.Text, f, new PointF(0, 0), fmt).Width;
                string ls = P(r.St, "letter-spacing"); if (ls != null && ls != "normal") w += (float)SvgUtil.Length(ls, 0, FontSize(r.St), 0) * r.Text.Length;
                return w;
            }
        }

        void CollectRuns(SvgSt s, StringFormat fmt, List<TRun> runs, ref float cx, ref float cy, ref int chunk, ref bool lastSpace, bool isRoot)
        {
            foreach (SvgElement c in s.E.Children)
            {
                if (c.Name == "#text")
                {
                    string t = Regex.Replace(c.Text ?? "", @"\s+", " ");
                    if (lastSpace && t.StartsWith(" ")) t = t.Substring(1);
                    if (t.Length == 0) continue;
                    TRun r = new TRun(); r.Text = t; r.St = s; r.X = cx; r.Y = cy; r.Chunk = chunk; r.W = Measure(r, fmt); runs.Add(r);
                    cx += r.W; lastSpace = t.EndsWith(" ");
                }
                else if (c.Name == "tspan" || c.Name == "a" || c.Name == "textPath")
                {
                    SvgSt cs = new SvgSt(); cs.E = c; cs.P = s;
                    string dd = Val(c, "display"); if (dd == "none") continue;
                    float[] xs = SvgUtil.Numbers(Val(c, "x")), ys = SvgUtil.Numbers(Val(c, "y")), dx = SvgUtil.Numbers(Val(c, "dx")), dy = SvgUtil.Numbers(Val(c, "dy"));
                    if (xs.Length > 0) { cx = xs[0]; chunk++; } if (ys.Length > 0) cy = ys[0];
                    if (dx.Length > 0) cx += dx[0]; if (dy.Length > 0) cy += dy[0];
                    CollectRuns(cs, fmt, runs, ref cx, ref cy, ref chunk, ref lastSpace, false);
                }
            }
        }

        void DrawText(SvgSt s)
        {
            using (GraphicsPath gp = BuildTextPath(s)) { if (gp.PointCount > 0) DrawShape(s, gp); }
        }

        // ---------------- images
        readonly Dictionary<string, Image> imgCache = new Dictionary<string, Image>();
        public void Dispose() { foreach (Image i in imgCache.Values) if (i != null) i.Dispose(); imgCache.Clear(); }

        static byte[] LoadHref(string href, string baseDir, out string mime)
        {
            mime = "";
            if (href.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int c = href.IndexOf(','); if (c < 0) return null; string meta = href.Substring(5, c - 5); mime = meta.Split(';')[0].ToLowerInvariant();
                string data = href.Substring(c + 1);
                if (meta.IndexOf(";base64", StringComparison.OrdinalIgnoreCase) >= 0) return Convert.FromBase64String(Regex.Replace(data, @"\s+", ""));
                return Encoding.UTF8.GetBytes(Uri.UnescapeDataString(data));
            }
            if (href.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || href.StartsWith("https:", StringComparison.OrdinalIgnoreCase)) return null;
            string p = href.StartsWith("file:///") ? Uri.UnescapeDataString(href.Substring(8)) : Uri.UnescapeDataString(href);
            if (!Path.IsPathRooted(p) && baseDir != null) p = Path.Combine(baseDir, p);
            if (!File.Exists(p)) return null;
            mime = p.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".svgz", StringComparison.OrdinalIgnoreCase) ? "image/svg+xml" : "";
            return File.ReadAllBytes(p);
        }

        void DrawImageEl(SvgSt s)
        {
            string vis = P(s, "visibility"); if (vis == "hidden" || vis == "collapse") return;
            string href = Val(s.E, "href"); if (href == null) return;
            string mime; byte[] bytes;
            try { bytes = LoadHref(href.Trim(), doc.BaseDirectory, out mime); } catch { return; }
            if (bytes == null) return;
            double x = LenX(s, "x", 0), y = LenY(s, "y", 0), w = LenX(s, "width", 0), h = LenY(s, "height", 0);
            Image img = null; bool own = false; float iw, ih;
            try
            {
                bool isSvg = mime.Contains("svg") || (bytes.Length > 5 && (Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 400)).Contains("<svg") || (bytes[0] == 0x1f && bytes[1] == 0x8b)));
                if (isSvg)
                {
                    Svg inner = Svg.FromBytes(bytes); iw = (float)inner.Width; ih = (float)inner.Height;
                    if (w <= 0) w = iw; if (h <= 0) h = ih;
                    float[] el = g.Transform.Elements; double scx = Math.Sqrt(el[0] * el[0] + el[1] * el[1]), scy = Math.Sqrt(el[2] * el[2] + el[3] * el[3]);
                    img = inner.Render((int)Math.Max(1, Math.Min(4096, Math.Ceiling(w * scx))), (int)Math.Max(1, Math.Min(4096, Math.Ceiling(h * scy)))); own = true;
                    iw = img.Width; ih = img.Height;
                    DrawImg(s, img, x, y, w, h, iw, ih, Val(s.E, "preserveAspectRatio") == null ? "none" : Val(s.E, "preserveAspectRatio"));
                    return;
                }
                if (!imgCache.TryGetValue(href, out img))
                {
                    using (MemoryStream ms = new MemoryStream(bytes)) using (Image raw = Image.FromStream(ms)) img = new Bitmap(raw);
                    imgCache[href] = img;
                }
                iw = img.Width; ih = img.Height; if (w <= 0) w = iw; if (h <= 0) h = ih;
                DrawImg(s, img, x, y, w, h, iw, ih, Val(s.E, "preserveAspectRatio"));
            }
            catch { }
            finally { if (own && img != null) img.Dispose(); }
        }

        void DrawImg(SvgSt s, Image img, double x, double y, double w, double h, float iw, float ih, string par)
        {
            using (Matrix vm = Svg.ViewportMatrix(0, 0, iw, ih, (float)x, (float)y, (float)w, (float)h, par))
            {
                PointF[] p = { new PointF(0, 0), new PointF(iw, ih) }; vm.TransformPoints(p);
                GraphicsState gs = g.Save();
                try
                {
                    ClipRect(new RectangleF((float)x, (float)y, (float)w, (float)h));
                    using (ImageAttributes ia = new ImageAttributes())
                    {
                        ia.SetWrapMode(WrapMode.TileFlipXY);
                        if (extraOpacity < 1) { ColorMatrix cm = new ColorMatrix(); cm.Matrix33 = extraOpacity; ia.SetColorMatrix(cm); }
                        g.DrawImage(img, new PointF[] { new PointF(p[0].X, p[0].Y), new PointF(p[1].X, p[0].Y), new PointF(p[0].X, p[1].Y) }, new RectangleF(0, 0, iw, ih), GraphicsUnit.Pixel, ia);
                    }
                }
                finally { g.Restore(gs); }
            }
        }
    }

    /// <summary>
    /// SVG document: parse once, render many times (thread-safe for concurrent renders).
    /// Supports shapes, paths, text, images, use/symbol, gradients, patterns, clip-paths, masks, Gaussian blur,
    /// full CSS (style sheets, selectors, specificity, !important, var()), SMIL and CSS @keyframes animation.
    /// Not supported: scripts (ignored), markers, filters other than feGaussianBlur, textPath, external resources over http.
    /// </summary>
    public sealed class Svg
    {
        const string SvgNs = "http://www.w3.org/2000/svg";
        internal readonly Dictionary<string, SvgElement> ById = new Dictionary<string, SvgElement>();
        SvgAnimSet anim = new SvgAnimSet();

        /// <summary>x / y attributes of the root element (normally 0).</summary>
        public double X { get; private set; }
        public double Y { get; private set; }
        /// <summary>Intrinsic size in px (from width/height, or the viewBox).</summary>
        public double Width { get; private set; }
        public double Height { get; private set; }
        public RectangleF ViewBox { get; private set; }
        public bool HasViewBox { get; private set; }
        public string PreserveAspectRatio { get; private set; }
        public SvgElement Root { get; private set; }
        /// <summary>Top-level child elements of the root &lt;svg&gt;.</summary>
        public List<SvgElement> Elements { get; private set; }
        public string BaseDirectory { get; set; }
        /// <summary>Background used by Render (default transparent). JPEG output always flattens on white if this is transparent.</summary>
        public Color Background = Color.Transparent;
        public bool IsAnimated { get { return anim.Any; } }
        /// <summary>Length in seconds of one full animation loop (0 when static).</summary>
        public double Duration { get { return anim.Duration; } }

        Svg() { Elements = new List<SvgElement>(); }

        public SvgElement GetElementById(string id) { SvgElement e; return ById.TryGetValue(id, out e) ? e : null; }

        // ------------------------------------------------------------ parsing
        public static Svg Load(string path)
        {
            Svg s = FromBytes(File.ReadAllBytes(path)); s.BaseDirectory = Path.GetDirectoryName(Path.GetFullPath(path)); return s;
        }
        public static Svg FromStream(Stream st) { MemoryStream ms = new MemoryStream(); st.CopyTo(ms); return FromBytes(ms.ToArray()); }
        public static Svg FromBytes(byte[] data)
        {
            if (data.Length > 2 && data[0] == 0x1f && data[1] == 0x8b)
                using (System.IO.Compression.GZipStream gz = new System.IO.Compression.GZipStream(new MemoryStream(data), System.IO.Compression.CompressionMode.Decompress))
                { MemoryStream o = new MemoryStream(); gz.CopyTo(o); data = o.ToArray(); }
            XmlReaderSettings rs = new XmlReaderSettings(); rs.DtdProcessing = DtdProcessing.Parse; rs.XmlResolver = null; rs.IgnoreComments = true; rs.IgnoreProcessingInstructions = true; rs.CheckCharacters = false;
            using (XmlReader r = XmlReader.Create(new MemoryStream(data), rs)) return ParseReader(r);
        }
        public static Svg Parse(string xml)
        {
            XmlReaderSettings rs = new XmlReaderSettings(); rs.DtdProcessing = DtdProcessing.Parse; rs.XmlResolver = null; rs.IgnoreComments = true; rs.IgnoreProcessingInstructions = true; rs.CheckCharacters = false;
            using (XmlReader r = XmlReader.Create(new StringReader(xml), rs)) return ParseReader(r);
        }

        static Svg ParseReader(XmlReader r)
        {
            Svg svg = new Svg(); Stack<SvgElement> st = new Stack<SvgElement>(); SvgElement root = null; bool advance = true;
            while (true)
            {
                if (advance) { if (!r.Read()) break; }
                advance = true;
                switch (r.NodeType)
                {
                    case XmlNodeType.Element:
                        {
                            if (r.NamespaceURI != "" && r.NamespaceURI != SvgNs) { r.Skip(); advance = false; continue; }
                            SvgElement el = new SvgElement(); el.Name = r.LocalName; bool empty = r.IsEmptyElement;
                            if (r.HasAttributes)
                            {
                                while (r.MoveToNextAttribute())
                                {
                                    string pf = r.Prefix, ln = r.LocalName;
                                    if (pf == "" || pf == null) { if (ln != "xmlns") el.Attributes[ln] = r.Value; }
                                    else if (pf == "xlink" && ln == "href") { if (!el.Attributes.ContainsKey("href")) el.Attributes["href"] = r.Value; }
                                    else if (pf == "xml" && ln == "space") el.Attributes["xml:space"] = r.Value;
                                }
                                r.MoveToElement();
                            }
                            if (root == null) { if (el.Name != "svg") throw new InvalidDataException("Root element is not <svg>."); root = el; }
                            else { SvgElement p = st.Peek(); el.Parent = p; p.Children.Add(el); }
                            if (!empty) st.Push(el);
                            break;
                        }
                    case XmlNodeType.Text: case XmlNodeType.CDATA: case XmlNodeType.Whitespace: case XmlNodeType.SignificantWhitespace:
                        if (st.Count > 0)
                        {
                            SvgElement p = st.Peek(); bool keep = p.Name == "style";
                            if (!keep) foreach (SvgElement a in st) if (a.Name == "text") { keep = true; break; }
                            if (keep) { SvgElement t = new SvgElement(); t.Name = "#text"; t.Text = r.Value; t.Parent = p; p.Children.Add(t); }
                        }
                        break;
                    case XmlNodeType.EndElement: if (st.Count > 0) st.Pop(); break;
                }
            }
            if (root == null) throw new InvalidDataException("Empty SVG document.");
            svg.Root = root; svg.Finish(); return svg;
        }

        void Finish()
        {
            List<SvgElement> all = new List<SvgElement>(); int idx = 0;
            Action<SvgElement> walk = null;
            walk = delegate(SvgElement e)
            {
                e.Index = idx++; all.Add(e);
                string id; if (e.Attributes.TryGetValue("id", out id)) { e.Id = id; if (!ById.ContainsKey(id)) ById[id] = e; }
                string cl; if (e.Attributes.TryGetValue("class", out cl)) e.Classes = cl.Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (SvgElement c in e.Children) walk(c);
            };
            walk(Root);
            SvgCss css = new SvgCss();
            foreach (SvgElement e in all)
                if (e.Name == "style")
                {
                    string type; if (e.Attributes.TryGetValue("type", out type) && type.Trim().Length > 0 && type.Trim().ToLowerInvariant() != "text/css") continue;
                    StringBuilder sb = new StringBuilder(); foreach (SvgElement t in e.Children) sb.Append(t.Text); css.AddSheet(sb.ToString());
                }
            foreach (SvgElement e in all) if (e.Name != "#text") css.Apply(e);
            foreach (SvgElement e in all) if (e.Name != "#text") ComputeBasic(e);
            foreach (SvgElement c in Root.Children) if (c.Name != "#text") Elements.Add(c);

            // root geometry
            string vb = Root.GetAttribute("viewBox"); float[] n = SvgUtil.Numbers(vb);
            HasViewBox = n.Length == 4 && n[2] > 0 && n[3] > 0;
            double vw = HasViewBox ? n[2] : 100, vh = HasViewBox ? n[3] : 100;
            string ws = Root.GetAttribute("width"), hs = Root.GetAttribute("height");
            bool wAbs = ws != null && !ws.Trim().EndsWith("%"), hAbs = hs != null && !hs.Trim().EndsWith("%");
            double w = wAbs ? SvgUtil.Length(ws, 0, 16, vw) : -1, h = hAbs ? SvgUtil.Length(hs, 0, 16, vh) : -1;
            if (w <= 0 && h <= 0) { w = vw; h = vh; }
            else if (w <= 0) w = HasViewBox ? h * vw / vh : h;
            else if (h <= 0) h = HasViewBox ? w * vh / vw : w;
            Width = w; Height = h; X = SvgUtil.Length(Root.GetAttribute("x"), 0, 16, 0); Y = SvgUtil.Length(Root.GetAttribute("y"), 0, 16, 0);
            ViewBox = HasViewBox ? new RectangleF(n[0], n[1], n[2], n[3]) : new RectangleF(0, 0, (float)w, (float)h);
            PreserveAspectRatio = Root.GetAttribute("preserveAspectRatio");

            anim.CollectSmil(Root, ById); anim.CollectCss(Root, css); anim.ComputeDuration();
        }

        static void ComputeBasic(SvgElement e)
        {
            Func<string, double> L = delegate(string n) { return SvgUtil.Length(e.GetAttribute(n), 0, 16, 0); };
            switch (e.Name)
            {
                case "circle": { double r = L("r"); e.X = L("cx") - r; e.Y = L("cy") - r; e.Width = e.Height = 2 * r; break; }
                case "ellipse": { double rx = L("rx"), ry = L("ry"); e.X = L("cx") - rx; e.Y = L("cy") - ry; e.Width = 2 * rx; e.Height = 2 * ry; break; }
                case "line": { double x1 = L("x1"), x2 = L("x2"), y1 = L("y1"), y2 = L("y2"); e.X = Math.Min(x1, x2); e.Y = Math.Min(y1, y2); e.Width = Math.Abs(x2 - x1); e.Height = Math.Abs(y2 - y1); break; }
                case "polyline": case "polygon":
                    {
                        float[] n = SvgUtil.Numbers(e.GetAttribute("points")); if (n.Length >= 2)
                        {
                            float x0 = n[0], x1 = n[0], y0 = n[1], y1 = n[1];
                            for (int i = 0; i + 1 < n.Length; i += 2) { x0 = Math.Min(x0, n[i]); x1 = Math.Max(x1, n[i]); y0 = Math.Min(y0, n[i + 1]); y1 = Math.Max(y1, n[i + 1]); }
                            e.X = x0; e.Y = y0; e.Width = x1 - x0; e.Height = y1 - y0;
                        }
                        break;
                    }
                case "path":
                    {
                        string d = e.GetAttribute("d"); if (d != null) using (GraphicsPath gp = SvgPathData.Build(d)) if (gp.PointCount > 1) { RectangleF b = gp.GetBounds(); e.X = b.X; e.Y = b.Y; e.Width = b.Width; e.Height = b.Height; }
                        break;
                    }
                default: e.X = L("x"); e.Y = L("y"); e.Width = L("width"); e.Height = L("height"); break;
            }
        }

        internal static Matrix ViewportMatrix(float vbx, float vby, float vbw, float vbh, float x, float y, float w, float h, string par)
        {
            string align = "xMidYMid", mode = "meet";
            if (par != null)
            {
                string[] t = par.Trim().Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries); int i = 0;
                if (i < t.Length && t[i] == "defer") i++;
                if (i < t.Length) align = t[i++]; if (i < t.Length) mode = t[i];
            }
            if (vbw <= 0 || vbh <= 0) return new Matrix(1, 0, 0, 1, x, y);
            if (align == "none") { float sx = w / vbw, sy = h / vbh; return new Matrix(sx, 0, 0, sy, x - vbx * sx, y - vby * sy); }
            float s = mode == "slice" ? Math.Max(w / vbw, h / vbh) : Math.Min(w / vbw, h / vbh);
            float ax = align.Contains("xMin") ? 0 : align.Contains("xMax") ? 1 : 0.5f, ay = align.Contains("YMin") ? 0 : align.Contains("YMax") ? 1 : 0.5f;
            float tx = x + (w - vbw * s) * ax, ty = y + (h - vbh * s) * ay;
            return new Matrix(s, 0, 0, s, tx - vbx * s, ty - vby * s);
        }

        // ------------------------------------------------------------ rendering
        void ResolveSize(ref int w, ref int h)
        {
            if (w <= 0 && h <= 0) { w = (int)Math.Round(Width); h = (int)Math.Round(Height); }
            else if (w <= 0) w = (int)Math.Round(h * Width / Height);
            else if (h <= 0) h = (int)Math.Round(w * Height / Width);
            if (w < 1) w = 1; if (h < 1) h = 1;
            if ((long)w * h > 400000000L) throw new ArgumentException("Requested size is too large.");
        }

        /// <summary>Renders at the document's own size (first animation frame).</summary>
        public Bitmap Render() { return Render(0, 0, false, 0); }
        /// <summary>Renders at the given size (0 = derive from aspect ratio / default).</summary>
        public Bitmap Render(int width, int height) { return Render(width, height, false, 0); }
        /// <summary>animated=false: first frame only. animated=true: frame at time 0.</summary>
        public Bitmap Render(int width, int height, bool animated) { return Render(width, height, animated, 0); }
        /// <summary>Renders the frame at <paramref name="time"/> seconds when animated is true.</summary>
        public Bitmap Render(int width, int height, bool animated, double time)
        { return RenderInternal(width, height, animated ? time : 0, Background); }

        Bitmap RenderInternal(int width, int height, double time, Color bg)
        {
            ResolveSize(ref width, ref height);
            Bitmap bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            try
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    SvgRenderer.Setup(g); if (bg.A > 0) g.Clear(bg);
                    using (Matrix m = ViewportMatrix(ViewBox.X, ViewBox.Y, ViewBox.Width, ViewBox.Height, 0, 0, width, height, PreserveAspectRatio)) RenderCore(g, m, width, height, time);
                }
            }
            catch { bmp.Dispose(); throw; }
            return bmp;
        }

        void RenderCore(Graphics g, Matrix baseMatrix, int cw, int ch, double time)
        {
            Dictionary<SvgElement, Dictionary<string, string>> ov = anim.Any ? anim.Evaluate(time) : null;
            SvgRenderer r = new SvgRenderer(this, g, cw, ch, ov);
            try { r.RenderDocument(baseMatrix); } finally { r.Dispose(); }
        }

        /// <summary>
        /// Renders a window onto the document (for zoom/pan viewers). zoom 1 = document size, pan in output pixels.
        /// Only the visible part is rasterised, so any zoom level stays sharp.
        /// </summary>
        public Bitmap RenderView(int viewWidth, int viewHeight, double zoom, double panX, double panY, bool animated, double time)
        {
            Bitmap bmp = new Bitmap(viewWidth, viewHeight, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp)) RenderViewTo(g, viewWidth, viewHeight, zoom, panX, panY, animated ? time : 0);
            return bmp;
        }

        void RenderViewTo(Graphics g, int vw, int vh, double zoom, double panX, double panY, double time)
        {
            SvgRenderer.Setup(g); if (Background.A > 0) g.Clear(Background);
            using (Matrix m = new Matrix())
            {
                m.Translate((float)panX, (float)panY); m.Scale((float)zoom, (float)zoom, MatrixOrder.Prepend);
                using (Matrix vm = ViewportMatrix(ViewBox.X, ViewBox.Y, ViewBox.Width, ViewBox.Height, 0, 0, (float)Width, (float)Height, PreserveAspectRatio)) m.Multiply(vm, MatrixOrder.Prepend);
                RenderCore(g, m, vw, vh, time);
            }
        }

        /// <summary>Renders straight into caller memory as premultiplied BGRA (e.g. a WPF WriteableBitmap back buffer). Thread-safe.</summary>
        public void RenderToBuffer(IntPtr scan0, int stride, int width, int height, bool animated, double time)
        {
            using (Bitmap b = new Bitmap(width, height, stride, PixelFormat.Format32bppPArgb, scan0))
            using (Graphics g = Graphics.FromImage(b))
            {
                SvgRenderer.Setup(g); g.Clear(Background.A > 0 ? Background : Color.Transparent);
                using (Matrix m = ViewportMatrix(ViewBox.X, ViewBox.Y, ViewBox.Width, ViewBox.Height, 0, 0, width, height, PreserveAspectRatio)) RenderCore(g, m, width, height, animated ? time : 0);
            }
        }

        /// <summary>Same as RenderView but into caller memory (premultiplied BGRA).</summary>
        public void RenderViewToBuffer(IntPtr scan0, int stride, int viewWidth, int viewHeight, double zoom, double panX, double panY, bool animated, double time)
        {
            using (Bitmap b = new Bitmap(viewWidth, viewHeight, stride, PixelFormat.Format32bppPArgb, scan0))
            using (Graphics g = Graphics.FromImage(b)) { g.Clear(Color.Transparent); RenderViewTo(g, viewWidth, viewHeight, zoom, panX, panY, animated ? time : 0); }
        }

        // ------------------------------------------------------------ saving
        public void Save(string filename) { Save(filename, 0, 0, false, 0); }
        public void Save(string filename, int width, int height) { Save(filename, width, height, false, 0); }
        public void Save(string filename, int width, int height, bool animated, double time)
        {
            string ext = Path.GetExtension(filename).ToLowerInvariant();
            bool jpg = ext == ".jpg" || ext == ".jpeg";
            using (Bitmap b = RenderInternal(width, height, animated ? time : 0, jpg && Background.A == 0 ? Color.White : Background)) SaveBitmap(b, filename);
        }

        static void SaveBitmap(Bitmap b, string filename)
        {
            string ext = Path.GetExtension(filename).ToLowerInvariant();
            switch (ext)
            {
                case ".jpg": case ".jpeg":
                    {
                        ImageCodecInfo ci = null; foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders()) if (c.FormatID == ImageFormat.Jpeg.Guid) ci = c;
                        using (EncoderParameters ep = new EncoderParameters(1)) { ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 92L); b.Save(filename, ci, ep); }
                        break;
                    }
                case ".bmp": b.Save(filename, ImageFormat.Bmp); break;
                case ".gif": b.Save(filename, ImageFormat.Gif); break;
                case ".tif": case ".tiff": b.Save(filename, ImageFormat.Tiff); break;
                default: b.Save(filename, ImageFormat.Png); break;
            }
        }

        /// <summary>Number of frames SaveFrames/RenderFrames produce for the given frame rate.</summary>
        public int GetFrameCount(int fps) { return IsAnimated && Duration > 0 ? Math.Max(1, (int)Math.Ceiling(Duration * fps - 1e-6)) : 1; }

        /// <summary>Lazily renders every frame of one animation loop. Caller disposes each bitmap.</summary>
        public IEnumerable<Bitmap> RenderFrames(int fps, int width, int height)
        {
            if (fps < 1) fps = 30; int n = GetFrameCount(fps);
            for (int i = 0; i < n; i++) yield return RenderInternal(width, height, (double)i / fps, Background);
        }

        /// <summary>Saves every frame as name_0000.ext etc. (extension decides the format). Returns the file names.</summary>
        public List<string> SaveFrames(string filenamePattern, int fps, int width, int height)
        {
            if (fps < 1) fps = 30;
            string dir = Path.GetDirectoryName(Path.GetFullPath(filenamePattern)), name = Path.GetFileNameWithoutExtension(filenamePattern), ext = Path.GetExtension(filenamePattern);
            if (ext.Length == 0) ext = ".png"; Directory.CreateDirectory(dir);
            List<string> files = new List<string>(); int i = 0; bool jpg = ext.ToLowerInvariant().StartsWith(".jp");
            int n = GetFrameCount(fps);
            for (; i < n; i++)
            {
                string f = Path.Combine(dir, name + "_" + i.ToString("D4") + ext);
                using (Bitmap b = RenderInternal(width, height, (double)i / fps, jpg && Background.A == 0 ? Color.White : Background)) SaveBitmap(b, f);
                files.Add(f);
            }
            return files;
        }

        public int SaveFrames(string filenamePattern) { return SaveFrames(filenamePattern, 30, 0, 0).Count; }

        /// <summary>Renders all frames into one sprite sheet image (columns = 0 picks a roughly square grid). Returns frame count.</summary>
        public int SaveSpriteSheet(string filename, int fps, int columns, int width, int height)
        {
            if (fps < 1) fps = 30; int n = GetFrameCount(fps); ResolveSize(ref width, ref height);
            if (columns <= 0) columns = (int)Math.Ceiling(Math.Sqrt(n)); columns = Math.Min(columns, n); int rows = (n + columns - 1) / columns;
            if ((long)columns * width > 32000 || (long)rows * height > 32000) throw new ArgumentException("Sprite sheet would be too large.");
            bool jpg = filename.ToLowerInvariant().EndsWith(".jpg") || filename.ToLowerInvariant().EndsWith(".jpeg");
            using (Bitmap sheet = new Bitmap(columns * width, rows * height, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(sheet))
                {
                    g.Clear(jpg ? Color.White : Color.Transparent);
                    for (int i = 0; i < n; i++)
                        using (Bitmap f = RenderInternal(width, height, (double)i / fps, Background))
                            g.DrawImageUnscaled(f, (i % columns) * width, (i / columns) * height);
                }
                SaveBitmap(sheet, filename);
            }
            return n;
        }

#if !NOWPF
        // ------------------------------------------------------------ WPF interop
        /// <summary>Frozen Pbgra32 BitmapSource.</summary>
        public System.Windows.Media.Imaging.BitmapSource ToBitmapSource() { return ToBitmapSource(0, 0, false, 0); }
        public System.Windows.Media.Imaging.BitmapSource ToBitmapSource(int width, int height) { return ToBitmapSource(width, height, false, 0); }
        public System.Windows.Media.Imaging.BitmapSource ToBitmapSource(int width, int height, bool animated, double time)
        {
            ResolveSize(ref width, ref height); int stride = width * 4; byte[] px = new byte[stride * height];
            GCHandle h = GCHandle.Alloc(px, GCHandleType.Pinned);
            try { RenderToBuffer(h.AddrOfPinnedObject(), stride, width, height, animated, time); } finally { h.Free(); }
            System.Windows.Media.Imaging.BitmapSource bs = System.Windows.Media.Imaging.BitmapSource.Create(width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32, null, px, stride);
            bs.Freeze(); return bs;
        }

        /// <summary>Same as ToBitmapSource but for a zoom/pan window (see RenderView).</summary>
        public System.Windows.Media.Imaging.BitmapSource ViewToBitmapSource(int viewWidth, int viewHeight, double zoom, double panX, double panY, bool animated, double time)
        {
            int stride = viewWidth * 4; byte[] px = new byte[stride * viewHeight];
            GCHandle h = GCHandle.Alloc(px, GCHandleType.Pinned);
            try { RenderViewToBuffer(h.AddrOfPinnedObject(), stride, viewWidth, viewHeight, zoom, panX, panY, animated, time); } finally { h.Free(); }
            System.Windows.Media.Imaging.BitmapSource bs = System.Windows.Media.Imaging.BitmapSource.Create(viewWidth, viewHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32, null, px, stride);
            bs.Freeze(); return bs;
        }

        /// <summary>Renders directly into a Pbgra32 WriteableBitmap's back buffer (call on the UI thread).</summary>
        public void RenderTo(System.Windows.Media.Imaging.WriteableBitmap wb, bool animated, double time)
        {
            wb.Lock();
            try
            {
                RenderToBuffer(wb.BackBuffer, wb.BackBufferStride, wb.PixelWidth, wb.PixelHeight, animated, time);
                wb.AddDirtyRect(new System.Windows.Int32Rect(0, 0, wb.PixelWidth, wb.PixelHeight));
            }
            finally { wb.Unlock(); }
        }

        public System.Windows.Media.Imaging.WriteableBitmap ToWriteableBitmap(int width, int height)
        {
            ResolveSize(ref width, ref height);
            System.Windows.Media.Imaging.WriteableBitmap wb = new System.Windows.Media.Imaging.WriteableBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32, null);
            RenderTo(wb, false, 0); return wb;
        }

        /// <summary>All frames as frozen BitmapSources (one loop).</summary>
        public List<System.Windows.Media.Imaging.BitmapSource> RenderFramesWpf(int fps, int width, int height)
        {
            List<System.Windows.Media.Imaging.BitmapSource> l = new List<System.Windows.Media.Imaging.BitmapSource>(); int n = GetFrameCount(fps);
            for (int i = 0; i < n; i++) l.Add(ToBitmapSource(width, height, true, (double)i / fps));
            return l;
        }
#endif
    }

}
