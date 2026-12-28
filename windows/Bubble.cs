using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Windows.Forms;

/// A speech bubble in screen pixels, independent of the pet's size.
sealed class BubbleLayer : IDisposable
{
    readonly Layer win = new Layer(false);
    Surface surf; string key = ""; int w, h; bool shown; Rectangle bounds;
    public Rectangle Bounds => bounds;
    public bool Shown => shown;

    public void Show(string text, float fontPx, float dpi, Rectangle work, int anchorX, int anchorY, float alpha)
    {
        if (string.IsNullOrWhiteSpace(text) || alpha <= 0.01f) { Hide(); return; }
        int maxTextWidth = Math.Max((int)(160 * dpi), Math.Min((int)(620 * dpi), (int)(work.Width * 0.75f)));
        string want = text + "\n" + fontPx.ToString("F1") + "|" + dpi.ToString("F2") + "|" + work.Width + "x" + work.Height;
        if (want != key || surf == null) { key = want; Build(text, fontPx, dpi, maxTextWidth, work.Height); }
        if (surf == null) { Hide(); return; }
        int x = Math.Max(work.Left + 4, Math.Min(work.Right - w - 4, anchorX - w / 2));
        int y = Math.Max(work.Top + 4, Math.Min(work.Bottom - h - 4, anchorY - h));
        bounds = new Rectangle(x, y, w, h);
        if (!shown) { win.Show(true); win.Raise(); shown = true; }
        win.Present(x, y, alpha);
    }

    public void Hide() { if (shown) { win.Show(false); shown = false; } bounds = Rectangle.Empty; }
    public Bitmap Preview(string text, float fontPx, float dpi, int maxTextWidth)
    {
        Build(text, fontPx, dpi, maxTextWidth, 100000);
        var copy = new Bitmap(w, h); using (var g = Graphics.FromImage(copy)) g.DrawImage(surf.bmp, 0, 0); return copy;
    }
    public void Dispose() { win.Dispose(); }

    static FontFamily PickFamily(string text)
    {
        string name = null;
        foreach (char c in text ?? "")
        {
            if (c >= 0x3040 && c < 0x3100) { name = "Yu Gothic UI"; break; }
            if (c >= 0x2E80 && c < 0xA000 || c >= 0xFF00 && c < 0xFFEF) { name = (Lang.Now.code ?? "").StartsWith("ja") ? "Yu Gothic UI" : "Microsoft YaHei"; break; }
            if (c >= 0xAC00 && c < 0xD7B0) { name = "Malgun Gothic"; break; }
            if (c >= 0x0900 && c < 0x0E00) { name = "Nirmala UI"; break; }
            if (c >= 0x0E00 && c < 0x0F00) { name = "Leelawadee UI"; break; }
        }
        if (name != null) { try { return new FontFamily(name); } catch (ArgumentException) { } }
        foreach (string n in new[] { "Comic Sans MS", "Segoe Print", "Segoe UI Black", "Segoe UI" })
            try { return new FontFamily(n); } catch (ArgumentException) { }
        return FontFamily.GenericSansSerif;
    }

    static float Measure(string s, FontFamily f, float size)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        using (var p = new GraphicsPath())
        {
            p.AddString(s, f, (int)FontStyle.Bold, size, new PointF(0, 0), StringFormat.GenericTypographic);
            return p.GetBounds().Width;
        }
    }

    static List<string> Wrap(string text, FontFamily f, float size, float maxW)
    {
        var lines = new List<string>();
        foreach (string para in (text ?? "").Split('\n'))
        {
            if (para.Length == 0) { lines.Add(""); continue; }
            string line = "";
            foreach (string raw in para.Split(' '))
            {
                string word = raw; if (word.Length == 0) continue;
                if (Measure(word, f, size) > maxW)
                {
                    if (line.Length > 0) { lines.Add(line); line = ""; }
                    while (word.Length > 0)
                    {
                        int cut = word.Length;
                        while (cut > 1 && Measure(word.Substring(0, cut), f, size) > maxW) cut--;
                        lines.Add(word.Substring(0, cut)); word = word.Substring(cut);
                    }
                    continue;
                }
                string cand = line.Length == 0 ? word : line + " " + word;
                if (Measure(cand, f, size) <= maxW) line = cand;
                else { if (line.Length > 0) lines.Add(line); line = word; }
            }
            lines.Add(line);
        }
        if (lines.Count == 0) lines.Add(" ");
        return lines;
    }

    static GraphicsPath Rounded(float x, float y, float ww, float hh, float r)
    {
        float rr = Math.Min(r, Math.Min(ww, hh) / 2f);
        var p = new GraphicsPath();
        p.AddArc(x, y, 2 * rr, 2 * rr, 180, 90);
        p.AddArc(x + ww - 2 * rr, y, 2 * rr, 2 * rr, 270, 90);
        p.AddArc(x + ww - 2 * rr, y + hh - 2 * rr, 2 * rr, 2 * rr, 0, 90);
        p.AddArc(x, y + hh - 2 * rr, 2 * rr, 2 * rr, 90, 90);
        p.CloseFigure(); return p;
    }

    void Build(string text, float fontPx, float dpi, int maxTextWidth, int workHeight)
    {
        var family = PickFamily(text);
        float fp = fontPx, lineHeight = 0, padX = 0, padY = 0, maxLine = 0; List<string> lines = null; int bubbleH = 0, tail = 0;
        while (true)
        {
            lines = Wrap(text, family, fp, maxTextWidth);
            maxLine = lines.Max(l => Measure(l, family, fp));
            lineHeight = fp * 1.28f; padX = 12 * dpi; padY = 10 * dpi;
            w = (int)Math.Ceiling(maxLine + 2 * padX) + 2;
            bubbleH = (int)Math.Ceiling(lines.Count * lineHeight + 2 * padY) + 2;
            tail = (int)Math.Ceiling(14 * dpi);
            h = bubbleH + tail;
            if (h <= Math.Max(40, workHeight - 12) || fp <= 8 * dpi) break;
            fp *= 0.9f;
        }
        int bw = w, bh = bubbleH;
        surf = win.Canvas(w, h); surf.Clear();
        using (var g = Graphics.FromImage(surf.bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.AntiAlias;
            var white = Color.FromArgb(250, 250, 247); var ink = Color.FromArgb(10, 10, 10);
            using (var pen = new Pen(ink, Math.Max(1.5f, 2f * dpi)))
            {
                using (var b = new SolidBrush(white))
                {
                    float cx = bw / 2f;
                    foreach (var (cy, r) in new[] { (bh + 1f * dpi, 5.5f * dpi), (bh + 9f * dpi, 3.5f * dpi) })
                    {
                        var oval = new RectangleF(cx - r, cy - r * 0.85f, 2 * r, 1.7f * r);
                        g.FillEllipse(b, oval); g.DrawEllipse(pen, oval);
                    }
                }
                using (var path = Rounded(1, 1, bw - 2, bh - 2, 12 * dpi))
                {
                    using (var b = new SolidBrush(white)) g.FillPath(b, path);
                    g.DrawPath(pen, path);
                }
                using (var inkBrush = new SolidBrush(ink))
                {
                    for (int i = 0; i < lines.Count; i++)
                    {
                        if (lines[i].Length == 0) continue;
                        using (var path = new GraphicsPath())
                        {
                            path.AddString(lines[i], family, (int)FontStyle.Bold, fp, new PointF(0, 0), StringFormat.GenericTypographic);
                            var b = path.GetBounds();
                            float x = (bw - b.Width) / 2 - b.X;
                            float y = padY + i * lineHeight + (lineHeight - b.Height) / 2 - b.Y;
                            using (var m = new Matrix()) { m.Translate(x, y); path.Transform(m); }
                            g.FillPath(inkBrush, path);
                        }
                    }
                }
            }
        }
    }
}
