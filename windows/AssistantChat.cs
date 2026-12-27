using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

/// A borderless chat bubble in the same hand-drawn style as the pet's speech bubbles.
sealed class AssistantChatWindow : Window
{
    readonly Model model; readonly AssistantHost host;
    readonly StackPanel messages = new StackPanel();
    readonly ScrollViewer scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly TextBox input = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 46, MaxHeight = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderThickness = new Thickness(0), Background = Brushes.Transparent, FontSize = 15, Padding = new Thickness(0), VerticalContentAlignment = VerticalAlignment.Center };
    readonly Button send, newChat;
    readonly TextBlock status = new TextBlock { Text = Lang.L("assistant.thinking"), FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(110, 90, 65)), Visibility = Visibility.Collapsed, Margin = new Thickness(2, 0, 0, 6) };
    bool busy;

    static readonly FontFamily HandFont = new FontFamily("Comic Sans MS, Segoe Print, Segoe UI Black, Segoe UI");
    static readonly Color Ink = Color.FromRgb(16, 16, 16), Paper = Color.FromRgb(250, 250, 247), Accent = Color.FromRgb(243, 203, 87);

    public AssistantChatWindow(Model m, AssistantHost h)
    {
        model = m; host = h; Title = Lang.L("assistant.chatTitle"); Width = 520; Height = 620; MinWidth = 360; MinHeight = 420;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; Topmost = true; ShowInTaskbar = false; FontFamily = HandFont;
        var root = new Grid { Margin = new Thickness(16) };
        var bubble = new Border
        {
            CornerRadius = new CornerRadius(22), Background = new SolidColorBrush(Paper), BorderBrush = new SolidColorBrush(Ink), BorderThickness = new Thickness(2.4),
            Padding = new Thickness(16, 12, 16, 14), Margin = new Thickness(0, 0, 0, 12),
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.25, Color = Colors.Black }
        };
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new Grid { Margin = new Thickness(0, 0, 0, 8), Background = Brushes.Transparent, Cursor = Cursors.SizeAll };
        header.MouseLeftButtonDown += (s, e) => { if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is DependencyObject d && !InsideButton(d)) { try { DragMove(); } catch { } } e.Handled = true; };
        header.Children.Add(new TextBlock { Text = Lang.L("assistant.chatTitle"), FontSize = 17, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Ink), VerticalAlignment = VerticalAlignment.Center });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        newChat = new Button { Content = Lang.L("assistant.newChat"), Height = 28, Padding = new Thickness(10, 0, 10, 0), FontSize = 12, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Ink), Background = new SolidColorBrush(Accent), BorderBrush = new SolidColorBrush(Ink), BorderThickness = new Thickness(1.2), Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 8, 0) };
        newChat.Click += (s, e) => StartNewDialog(); actions.Children.Add(newChat);
        var close = new Button { Content = "✕", Width = 28, Height = 28, FontSize = 14, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Ink), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = Cursors.Hand, ToolTip = Lang.L("assistant.close") };
        close.Click += (s, e) => Close(); actions.Children.Add(close); header.Children.Add(actions);
        Grid.SetRow(header, 0); grid.Children.Add(header);

        scroll.Content = messages; scroll.Margin = new Thickness(0, 0, 0, 6); scroll.Padding = new Thickness(0, 0, 4, 0);
        Grid.SetRow(scroll, 1); grid.Children.Add(scroll);

        var footer = new StackPanel();
        footer.Children.Add(status);
        var inputRow = new Grid(); inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var inputBorder = new Border { CornerRadius = new CornerRadius(13), Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(70, 60, 50)), BorderThickness = new Thickness(1.5), Padding = new Thickness(10, 8, 10, 8), MinHeight = 48 };
        inputBorder.Child = input; Grid.SetColumn(inputBorder, 0); inputRow.Children.Add(inputBorder);
        send = new Button { Content = Lang.L("assistant.send"), Width = 104, Height = 46, Margin = new Thickness(9, 0, 0, 0), FontSize = 14, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Ink), Background = new SolidColorBrush(Accent), BorderBrush = new SolidColorBrush(Ink), BorderThickness = new Thickness(1.5), Cursor = Cursors.Hand };
        Grid.SetColumn(send, 1); inputRow.Children.Add(send);
        footer.Children.Add(inputRow); Grid.SetRow(footer, 2); grid.Children.Add(footer);
        bubble.Child = grid; root.Children.Add(bubble);

        // two little tail bubbles under the speech bubble
        var tail = new Canvas { Width = 48, Height = 20, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false };
        var t1 = new Ellipse { Width = 20, Height = 15, Fill = new SolidColorBrush(Paper), Stroke = new SolidColorBrush(Ink), StrokeThickness = 2.2 }; Canvas.SetLeft(t1, 6); Canvas.SetTop(t1, 0); tail.Children.Add(t1);
        var t2 = new Ellipse { Width = 9, Height = 8, Fill = new SolidColorBrush(Paper), Stroke = new SolidColorBrush(Ink), StrokeThickness = 2 }; Canvas.SetLeft(t2, 27); Canvas.SetTop(t2, 10); tail.Children.Add(t2);
        root.Children.Add(tail);
        Content = root;
        input.KeyDown += (s, e) => { if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { SendClick(); e.Handled = true; } };
        send.Click += (s, e) => SendClick();
        input.ToolTip = Lang.L("assistant.placeholder");
        Loaded += (s, e) => { LoadHistory(); FocusInput(); };
    }

    public void FocusInput() { input.Focus(); Keyboard.Focus(input); }

    static bool InsideButton(DependencyObject d)
    {
        while (d != null) { if (d is Button) return true; d = VisualTreeHelper.GetParent(d); }
        return false;
    }

    public void Receive(string text)
    {
        busy = false; send.IsEnabled = true; newChat.IsEnabled = true; status.Visibility = Visibility.Collapsed;
        AddBubble(text, false); FocusInput();
    }

    void StartNewDialog()
    {
        if (busy) return;
        messages.Children.Clear(); host.ResetChat(); FocusInput();
    }

    void SendClick()
    {
        if (busy) return;
        string text = input.Text.Trim(); if (text.Length == 0) return;
        input.Clear(); AddBubble(text, true); busy = true; send.IsEnabled = false; newChat.IsEnabled = false; status.Visibility = Visibility.Visible;
        host.SendAsk(text);
    }

    void AddBubble(string text, bool mine)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontFamily = HandFont, FontSize = 15, Foreground = new SolidColorBrush(Ink), LineHeight = 21 };
        var bubble = new Border
        {
            Child = block, CornerRadius = new CornerRadius(14), Padding = new Thickness(11, 7, 11, 7), Margin = new Thickness(6, 3, 6, 3), MaxWidth = 360,
            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Background = new SolidColorBrush(mine ? Color.FromRgb(243, 226, 170) : Color.FromRgb(255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 16, 16, 16)), BorderThickness = new Thickness(1)
        };
        messages.Children.Add(bubble);
        scroll.ScrollToEnd();
    }

    void LoadHistory()
    {
        try
        {
            string file = System.IO.Path.Combine(Store.Folder, "assistant", "chat", DateTime.Now.ToString("yyyy-MM-dd") + ".log");
            if (!File.Exists(file)) return;
            foreach (string raw in File.ReadAllLines(file, Encoding.UTF8))
            {
                string line = raw.TrimStart('\uFEFF');
                int close = line.IndexOf("] ", StringComparison.Ordinal); if (close < 0) continue;
                string rest = line.Substring(close + 2);
                int colon = rest.IndexOf(": ", StringComparison.Ordinal); if (colon < 0) continue;
                string who = rest.Substring(0, colon), text = rest.Substring(colon + 2);
                bool mine = who == "Пользователь" || string.Equals(who, "User", StringComparison.OrdinalIgnoreCase);
                if (!mine && who != "Помощник" && !string.Equals(who, "Assistant", StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrWhiteSpace(text)) AddBubble(text, mine);
            }
            scroll.ScrollToEnd();
        }
        catch { }
    }
}
