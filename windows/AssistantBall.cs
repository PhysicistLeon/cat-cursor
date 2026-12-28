using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

/// A small draggable yarn ball that appears while the assistant plugin is running.
sealed class AssistantBall : Window
{
    readonly Model model; readonly AssistantHost host; readonly Action openChat; readonly ContextMenu menu = new ContextMenu();
    readonly Pic ballView; readonly DispatcherTimer anim = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
    readonly Stopwatch clock = Stopwatch.StartNew();
    double vx, vy, rotation, lastMs, lastDragMs, travelStartMs;
    bool dragging, moved, online;
    Point dragStartCursor, dragStartWindow, travelFrom, travelTarget;
    bool traveling;

    struct WinPoint { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out WinPoint p);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int idx);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int idx, int value);

    public AssistantBall(Model m, AssistantHost h, Action showChat)
    {
        model = m; host = h; openChat = showChat; online = h.Online; Title = Lang.L("assistant.title"); Width = 52; Height = 52; WindowStyle = WindowStyle.None; AllowsTransparency = true;
        Background = Brushes.Transparent; Topmost = true; ShowInTaskbar = false; ShowActivated = false; ResizeMode = ResizeMode.NoResize; Focusable = false;
        ballView = new Pic(52, 52, (g, z) =>
        {
            g.DrawEllipse(new SolidColorBrush(Color.FromArgb(42, 0, 0, 0)), null, new Point(26, 31), 18, 7);
            Toy.Ball(g, 26, 26, 18, Model.Red ? "C23A54" : "E5B437", rotation);
            g.DrawEllipse(new SolidColorBrush(online ? Color.FromRgb(46, 184, 114) : Color.FromRgb(160, 166, 170)), new Pen(new SolidColorBrush(Color.FromRgb(20, 20, 20)), 1.2), new Point(36, 14), 3.2, 3.2);
        }) { ToolTip = Lang.L("assistant.title") };
        Content = ballView;
        anim.Tick += (s, e) => Tick();
        Loaded += (s, e) => Position();
        MouseLeftButtonDown += Down;
        MouseMove += Move;
        MouseLeftButtonUp += Up;
        MouseRightButtonDown += (s, e) => { OpenMenu(); e.Handled = true; };
    }

    public void SetOnline(bool value) { if (online == value) return; online = value; ballView.InvalidateVisual(); }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var h = new WindowInteropHelper(this).Handle;
        int ex = GetWindowLong(h, -20);
        SetWindowLong(h, -20, ex | 0x08000000 | 0x00000080);      // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
    }

    Point CursorDip()
    {
        GetCursorPos(out var p); var dpi = VisualTreeHelper.GetDpi(this);
        return new Point(p.X / (dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX), p.Y / (dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY));
    }

    static double Clamp(double v, double lo, double hi) => Math.Max(lo, Math.Min(hi, v));

    void Position()
    {
        var a = SystemParameters.WorkArea;
        Left = Math.Max(a.Left, a.Right - Width - 16); Top = Math.Max(a.Top, a.Bottom - Height - 16);
    }

    void Down(object sender, MouseButtonEventArgs e)
    {
        dragging = true; moved = false; traveling = false; anim.Stop(); vx = vy = 0;
        dragStartCursor = CursorDip(); dragStartWindow = new Point(Left, Top); lastDragMs = clock.Elapsed.TotalMilliseconds;
        ballView.CaptureMouse(); e.Handled = true;
    }

    void Move(object sender, MouseEventArgs e)
    {
        if (!dragging || e.LeftButton != MouseButtonState.Pressed) return;
        var p = CursorDip(); double dx = p.X - dragStartCursor.X, dy = p.Y - dragStartCursor.Y;
        if (Math.Abs(dx) + Math.Abs(dy) > 4) moved = true;
        var a = SystemParameters.WorkArea;
        double nx = Clamp(dragStartWindow.X + dx, a.Left, Math.Max(a.Left, a.Right - Width));
        double ny = Clamp(dragStartWindow.Y + dy, a.Top, Math.Max(a.Top, a.Bottom - Height));
        double now = clock.Elapsed.TotalMilliseconds, dt = Math.Max(8, now - lastDragMs) / 1000.0;
        double mx = nx - Left, my = ny - Top;
        vx = mx / dt; vy = my / dt; rotation += mx * 0.8; Left = nx; Top = ny; lastDragMs = now;
        ballView.InvalidateVisual(); e.Handled = true;
    }

    void Up(object sender, MouseButtonEventArgs e)
    {
        if (!dragging) return;
        dragging = false; ballView.ReleaseMouseCapture(); e.Handled = true;
        if (!moved) { vx = vy = 0; OpenMenu(); }
        else if (Math.Sqrt(vx * vx + vy * vy) > 25) { lastMs = clock.Elapsed.TotalMilliseconds; anim.Start(); }
        else { vx = vy = 0; }
    }

    void Tick()
    {
        double now = clock.Elapsed.TotalMilliseconds, dt = Math.Max(0.001, (now - lastMs) / 1000.0); lastMs = now;
        var a = SystemParameters.WorkArea; double maxX = Math.Max(a.Left, a.Right - Width), maxY = Math.Max(a.Top, a.Bottom - Height);
        if (traveling)
        {
            double t = Math.Min(1, (now - travelStartMs) / 450.0), e = t * t * (3 - 2 * t);
            double nx = travelFrom.X + (travelTarget.X - travelFrom.X) * e, ny = travelFrom.Y + (travelTarget.Y - travelFrom.Y) * e;
            rotation += (nx - Left) * 0.8; Left = nx; Top = ny; ballView.InvalidateVisual();
            if (t >= 1) { traveling = false; anim.Stop(); }
            return;
        }
        if (dragging) return;
        double x = Left + vx * dt, y = Top + vy * dt;
        if (x < a.Left) { x = a.Left; vx = Math.Abs(vx) * 0.7; } if (x > maxX) { x = maxX; vx = -Math.Abs(vx) * 0.7; }
        if (y < a.Top) { y = a.Top; vy = Math.Abs(vy) * 0.7; } if (y > maxY) { y = maxY; vy = -Math.Abs(vy) * 0.7; }
        rotation += vx * dt * 0.8; Left = x; Top = y; ballView.InvalidateVisual();
        double f = Math.Exp(-1.6 * dt); vx *= f; vy *= f;
        if (Math.Sqrt(vx * vx + vy * vy) < 12) { vx = vy = 0; anim.Stop(); }
    }

    /// Roll to a window rectangle from the plugin (in screen pixels): the ball appears inside that area.
    public void MoveToArea(int left, int top, int right, int bottom)
    {
        if (right <= left || bottom <= top || dragging) return;
        var dpi = VisualTreeHelper.GetDpi(this); double sx = dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX, sy = dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY;
        double dl = left / sx, dt = top / sy, dr = right / sx, db = bottom / sy;
        var a = SystemParameters.WorkArea;
        double minX = Math.Max(a.Left, dl + 8), maxX = Math.Min(a.Right - Width, dr - Width - 8);
        double minY = Math.Max(a.Top, dt + 8), maxY = Math.Min(a.Bottom - Height, db - Height - 8);
        if (minX > maxX) { minX = a.Left; maxX = Math.Max(a.Left, a.Right - Width); }
        if (minY > maxY) { minY = a.Top; maxY = Math.Max(a.Top, a.Bottom - Height); }
        double tx = Clamp(dr - Width - 14, minX, maxX), ty = Clamp(db - Height - 14, minY, maxY);
        if (Math.Abs(tx - Left) < 2 && Math.Abs(ty - Top) < 2) return;
        vx = vy = 0; travelFrom = new Point(Left, Top); travelTarget = new Point(tx, ty); travelStartMs = clock.Elapsed.TotalMilliseconds; lastMs = travelStartMs; traveling = true; anim.Start();
    }

    void OpenMenu()
    {
        menu.Items.Clear();
        Add("assistant.ask", () => openChat());
        Add("assistant.summary", () => host.SendSummary());
        Add("assistant.history", () => host.SendHistory());
        menu.Items.Add(new Separator());
        Add("assistant.wiki", OpenWiki);
        Add("assistant.disable", () => { model.set.assistant = false; model.SaveSoon(); Hide(); });
        menu.PlacementTarget = this; menu.Placement = PlacementMode.MousePoint; menu.IsOpen = true;
    }

    void Add(string key, Action action)
    {
        var item = new MenuItem { Header = Lang.L(key) }; item.Click += (s, e) => action(); menu.Items.Add(item);
    }

    void OpenWiki()
    {
        string dir = Path.Combine(Store.Folder, "assistant", "wiki");
        try { Directory.CreateDirectory(dir); Process.Start("explorer.exe", "\"" + dir + "\""); } catch { }
    }

    static Window Dialog(string title, double width, double height) => new Window
    {
        Title = title, Width = width, Height = height, WindowStartupLocation = WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize,
        Topmost = true, ShowInTaskbar = false
    };

    public static void ShowAnswer(string text)
    {
        var w = Dialog(Lang.L("assistant.title"), 580, 400);
        var panel = new DockPanel { Margin = new Thickness(14) };
        var close = new Button { Content = Lang.L("assistant.close"), Width = 100, Height = 30, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0), IsCancel = true, IsDefault = true };
        DockPanel.SetDock(close, Dock.Bottom); panel.Children.Add(close);
        var box = new TextBox { Text = text, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 13, Padding = new Thickness(8) };
        panel.Children.Add(box); w.Content = panel; w.ShowDialog();
    }
}
