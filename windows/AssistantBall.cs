using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

/// A small yarn ball that appears while the assistant plugin is running and opens its menu on click.
sealed class AssistantBall : Window
{
    readonly Model model; readonly AssistantHost host; readonly Action openChat; readonly ContextMenu menu = new ContextMenu();

    public AssistantBall(Model m, AssistantHost h, Action showChat)
    {
        model = m; host = h; openChat = showChat; Title = Lang.L("assistant.title"); Width = 52; Height = 52; WindowStyle = WindowStyle.None; AllowsTransparency = true;
        Background = Brushes.Transparent; Topmost = true; ShowInTaskbar = false; ShowActivated = false; ResizeMode = ResizeMode.NoResize; Focusable = false;
        var ball = new Pic(52, 52, (g, z) =>
        {
            g.DrawEllipse(new SolidColorBrush(Color.FromArgb(42, 0, 0, 0)), null, new Point(26, 31), 18, 7);
            Toy.Ball(g, 26, 26, 18, Model.Red ? "C23A54" : "E5B437", 0);
            g.DrawEllipse(Brushes.White, new Pen(new SolidColorBrush(Color.FromRgb(20, 20, 20)), 1.2), new Point(36, 14), 3.2, 3.2);
        }) { ToolTip = Lang.L("assistant.title") };
        Content = ball;
        Loaded += (s, e) => Position();
        MouseLeftButtonDown += (s, e) => { OpenMenu(); e.Handled = true; };
        MouseRightButtonDown += (s, e) => { OpenMenu(); e.Handled = true; };
    }

    void Position()
    {
        var a = SystemParameters.WorkArea;
        Left = Math.Max(a.Left, a.Right - Width - 16); Top = Math.Max(a.Top, a.Bottom - Height - 16);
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

    void Ask()
    {
        var w = Dialog(Lang.L("assistant.ask"), 460, 200);
        var panel = new DockPanel { Margin = new Thickness(14) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var cancel = new Button { Content = Lang.L("assistant.cancel"), Width = 90, Height = 28, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var send = new Button { Content = Lang.L("assistant.send"), Width = 100, Height = 28, IsDefault = true };
        buttons.Children.Add(cancel); buttons.Children.Add(send);
        DockPanel.SetDock(buttons, Dock.Bottom); panel.Children.Add(buttons);
        var box = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 13, Padding = new Thickness(8) };
        panel.Children.Add(box); w.Content = panel; w.Loaded += (s, e) => box.Focus();
        send.Click += (s, e) => { string text = box.Text.Trim(); if (text.Length == 0) return; w.Close(); host.SendAsk(text); };
        w.ShowDialog();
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
