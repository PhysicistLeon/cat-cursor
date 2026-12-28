using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;

/// Two real clickable buttons shown briefly below a proactive advice bubble.
sealed class AdviceRating : IDisposable
{
    public const string UsefulText = "Полезно";
    public const string NotUsefulText = "Не полезно";
    public const string UsefulVote = "useful";
    public const string NotUsefulVote = "not-useful";
    const int WmMouseActivate = 0x21, MaNoActivate = 3;
    const int WmMouseMove = 0x200, WmLButtonDown = 0x201, WmLButtonUp = 0x202;

    sealed class RatingLayer : Layer
    {
        readonly AdviceRating owner;
        public RatingLayer(AdviceRating owner) : base(true) { this.owner = owner; }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmMouseActivate) { m.Result = (IntPtr)MaNoActivate; return; }      // a click must never activate or focus the button window
            if (owner != null && owner.HandleMessage(m)) return;
            base.WndProc(ref m);
        }
    }

    readonly RatingLayer win;
    Surface surf;
    int w, h, hover = -1, pressed = -1;
    bool shown, dirty = true;
    float dpi = 1f;
    Action<string> onVote;
    Rectangle useful, notUseful, screenBounds, lastPresented;

    public AdviceRating() { win = new RatingLayer(this); }

    public bool Shown => shown;
    public bool Voted { get; private set; }
    public string LastVote { get; private set; }
    public IntPtr WindowHandle => win.Handle;
    public Rectangle ScreenBounds => screenBounds;
    public Rectangle UsefulBounds => useful;
    public Rectangle NotUsefulBounds => notUseful;

    static FontFamily ButtonFamily()
    {
        foreach (string name in new[] { "Segoe UI", "Segoe UI Semibold", "Segoe UI Black" })
            try { return new FontFamily(name); } catch (ArgumentException) { }
        return FontFamily.GenericSansSerif;
    }

    static float Measure(string text, FontFamily family, float size)
    {
        using (var path = new GraphicsPath())
        {
            path.AddString(text, family, (int)FontStyle.Bold, size, new PointF(0, 0), StringFormat.GenericTypographic);
            return path.GetBounds().Width;
        }
    }

    static GraphicsPath Rounded(float x, float y, float ww, float hh, float r)
    {
        float rr = Math.Min(r, Math.Min(ww, hh) / 2f);
        var p = new GraphicsPath();
        p.AddArc(x, y, 2 * rr, 2 * rr, 180, 90);
        p.AddArc(x + ww - 2 * rr, y, 2 * rr, 2 * rr, 270, 90);
        p.AddArc(x + ww - 2 * rr, y + hh - 2 * rr, 2 * rr, 2 * rr, 0, 90);
        p.AddArc(x, y + hh - 2 * rr, 2 * rr, 2 * rr, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static Size MeasureButtons(float scale, out Rectangle usefulLocal, out Rectangle notUsefulLocal)
    {
        if (scale <= 0) scale = 1f;
        float fontSize = 12f * scale;
        float padX = 11f * scale;
        int gap = Math.Max(2, (int)Math.Ceiling(6f * scale));
        float height = Math.Max(28f * scale, fontSize * 1.25f + 12f * scale);
        var family = ButtonFamily();
        int w1 = Math.Max((int)Math.Ceiling(56f * scale), (int)Math.Ceiling(Measure(UsefulText, family, fontSize) + 2 * padX));
        int w2 = Math.Max((int)Math.Ceiling(56f * scale), (int)Math.Ceiling(Measure(NotUsefulText, family, fontSize) + 2 * padX));
        int hh = (int)Math.Ceiling(height);
        usefulLocal = new Rectangle(0, 0, w1, hh);
        notUsefulLocal = new Rectangle(w1 + gap, 0, w2, hh);
        return new Size(w1 + gap + w2, hh);
    }

    public static Point PlaceWindow(Rectangle bubble, Rectangle work, Size buttons, float scale)
    {
        if (scale <= 0) scale = 1f;
        int margin = Math.Max(4, (int)Math.Round(4f * scale));
        int gap = Math.Max(2, (int)Math.Round(2f * scale));
        int x = bubble.Left + (bubble.Width - buttons.Width) / 2;
        int y = bubble.Bottom + gap;
        int minX = work.Left + margin, maxX = work.Right - buttons.Width - margin;
        int minY = work.Top + margin, maxY = work.Bottom - buttons.Height - margin;
        if (maxX < minX) x = work.Left + Math.Max(0, (work.Width - buttons.Width) / 2);
        else x = Math.Max(minX, Math.Min(maxX, x));
        if (maxY < minY) y = work.Top + Math.Max(0, (work.Height - buttons.Height) / 2);
        else y = Math.Max(minY, Math.Min(maxY, y));
        return new Point(x, y);
    }

    void EnsureSurface(float scale)
    {
        if (surf != null && Math.Abs(dpi - scale) < 0.001f) return;
        dpi = scale <= 0 ? 1f : scale;
        Size size = MeasureButtons(dpi, out useful, out notUseful);
        w = size.Width; h = size.Height;
        surf = win.Canvas(w, h);
        dirty = true;
    }

    static void DrawButton(Graphics g, FontFamily family, Rectangle rect, string text, int index, int hoverIndex, int pressedIndex, float scale)
    {
        var white = Color.FromArgb(250, 250, 247);
        var ink = Color.FromArgb(18, 18, 18);
        Color fill = index == pressedIndex ? Color.FromArgb(219, 224, 231) : (index == hoverIndex ? Color.FromArgb(238, 241, 246) : white);
        using (var path = Rounded(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1, rect.Height - 1, rect.Height / 2f))
        {
            using (var b = new SolidBrush(fill)) g.FillPath(b, path);
            using (var pen = new Pen(ink, Math.Max(1.2f, 1.4f * scale))) g.DrawPath(pen, path);
        }
        using (var path = new GraphicsPath())
        {
            path.AddString(text, family, (int)FontStyle.Bold, 12f * scale, new PointF(0, 0), StringFormat.GenericTypographic);
            var b = path.GetBounds();
            float x = rect.X + (rect.Width - b.Width) / 2 - b.X;
            float y = rect.Y + (rect.Height - b.Height) / 2 - b.Y;
            using (var m = new Matrix()) { m.Translate(x, y); path.Transform(m); }
            using (var inkBrush = new SolidBrush(ink)) g.FillPath(inkBrush, path);
        }
    }

    void PaintCurrent()
    {
        if (surf == null) return;
        surf.Clear();
        using (var g = Graphics.FromImage(surf.bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            var family = ButtonFamily();
            DrawButton(g, family, useful, UsefulText, 0, hover, pressed, dpi);
            DrawButton(g, family, notUseful, NotUsefulText, 1, hover, pressed, dpi);
        }
    }

    void PresentNow()
    {
        if (surf == null || screenBounds.Width <= 0) return;
        PaintCurrent();
        win.Present(screenBounds.X, screenBounds.Y, 1);
        lastPresented = screenBounds;
        dirty = false;
    }

    public Bitmap Preview(float scale, int hoverIndex = -1, int pressedIndex = -1)
    {
        if (scale <= 0) scale = 1f;
        Size size = MeasureButtons(scale, out Rectangle u, out Rectangle n);
        var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            var family = ButtonFamily();
            DrawButton(g, family, u, UsefulText, 0, hoverIndex, pressedIndex, scale);
            DrawButton(g, family, n, NotUsefulText, 1, hoverIndex, pressedIndex, scale);
        }
        return bmp;
    }

    public void Show(Rectangle bubble, Rectangle work, float scale, Action<string> vote)
    {
        if (vote == null || bubble.Width <= 0 || bubble.Height <= 0 || work.Width <= 0 || work.Height <= 0) { Hide(); return; }
        if (scale <= 0) scale = 1f;
        if (!shown || !ReferenceEquals(onVote, vote))
        {
            Voted = false; pressed = -1; hover = -1; dirty = true;
        }
        onVote = vote;
        EnsureSurface(scale);
        Point at = PlaceWindow(bubble, work, new Size(w, h), scale);
        screenBounds = new Rectangle(at.X, at.Y, w, h);
        if (!shown || dirty || screenBounds != lastPresented) PresentNow();
        if (!shown) { win.Show(true); win.Raise(); shown = true; }
    }

    public void Hide()
    {
        pressed = -1; hover = -1; onVote = null;
        if (shown) { win.Show(false); shown = false; }
        screenBounds = Rectangle.Empty;
        lastPresented = Rectangle.Empty;
    }

    public bool ClickAt(int clientX, int clientY)
    {
        if (!shown || Voted || onVote == null) return false;
        int index = Hit(clientX, clientY);
        return index >= 0 && Vote(index);
    }

    int Hit(int x, int y)
    {
        if (useful.Contains(x, y)) return 0;
        if (notUseful.Contains(x, y)) return 1;
        return -1;
    }

    bool Vote(int index)
    {
        if (Voted || onVote == null) return false;
        var callback = onVote;
        string vote = index == 0 ? UsefulVote : NotUsefulVote;
        Voted = true; LastVote = vote;
        Hide();                                         // hide before the callback so one display can only vote once and nothing invisible stays clickable
        try { callback(vote); } catch { }
        return true;
    }

    bool HandleMessage(Message m)
    {
        long lp = m.LParam.ToInt64();
        int x = (short)(lp & 0xFFFF), y = (short)((lp >> 16) & 0xFFFF);
        if (m.Msg == WmMouseMove)
        {
            if (!shown) return true;
            int next = Hit(x, y);
            if (next != hover) { hover = next; PresentNow(); }
            return true;
        }
        if (m.Msg == WmLButtonDown)
        {
            if (!shown) return true;
            pressed = Hit(x, y);
            if (pressed >= 0) { hover = pressed; PresentNow(); }
            return true;
        }
        if (m.Msg == WmLButtonUp)
        {
            int wasPressed = pressed;
            pressed = -1;
            if (!shown) return true;
            if (wasPressed >= 0 && Hit(x, y) == wasPressed) Vote(wasPressed);
            else { hover = Hit(x, y); PresentNow(); }
            return true;
        }
        return false;
    }

    public void Dispose()
    {
        Hide();
        win.Dispose();
        surf = null;
    }
}
