using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

/// Non-modal yes/no prompt styled like a speech card above the taskbar.
static class AssistantPrompt
{
    public static void Show(string text, Action<bool> answered)
    {
        var app = Application.Current;
        if (app == null) { answered(false); return; }
        app.Dispatcher.BeginInvoke(new Action(() => Build(text, answered).Show()));
    }

    internal static Window Build(string text, Action<bool> answered)
    {
            bool done = false;
            var window = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Topmost = true, ShowActivated = false,
                SizeToContent = SizeToContent.WidthAndHeight, MaxWidth = 440
            };
            var content = new StackPanel();
            content.Children.Add(new TextBlock
            {
                Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(30, 30, 30)),
                FontFamily = new FontFamily("Segoe UI"), LineHeight = 20
            });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            Func<string, bool, Button> make = (label, yes) =>
            {
                var b = new Button
                {
                    Content = label, MinWidth = 84, Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(8, 0, 0, 0),
                    FontSize = 13, Cursor = System.Windows.Input.Cursors.Hand, Background = new SolidColorBrush(yes ? Color.FromRgb(216, 57, 47) : Color.FromRgb(232, 232, 226)),
                    Foreground = new SolidColorBrush(yes ? Colors.White : Color.FromRgb(40, 40, 40)), BorderThickness = new Thickness(0)
                };
                b.Click += (o, e) => { if (done) return; done = true; window.Close(); answered(yes); };
                return b;
            };
            buttons.Children.Add(make(Lang.L("assistant.no"), false));
            buttons.Children.Add(make(Lang.L("assistant.yes"), true));
            content.Children.Add(buttons);
            var border = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(250, 250, 247)), BorderBrush = new SolidColorBrush(Color.FromRgb(208, 208, 198)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(16), Padding = new Thickness(18, 14, 18, 12), MaxWidth = 420,
                Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.24, Color = Colors.Black }
            };
            border.Child = content;
            window.Content = border;
            window.Closed += (o, e) => { if (!done) { done = true; answered(false); } };
            window.Loaded += (o, e) =>
            {
                Rect work = SystemParameters.WorkArea;
                window.Left = Math.Max(work.Left + 12, work.Right - window.ActualWidth - 24);
                window.Top = Math.Max(work.Top + 12, work.Bottom - window.ActualHeight - 24);
            };
            return window;
    }
}
