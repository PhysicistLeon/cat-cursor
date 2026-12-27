using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

/// A persistent chat window: the user can send several messages in a row and read the conversation.
sealed class AssistantChatWindow : Window
{
    readonly Model model; readonly AssistantHost host;
    readonly StackPanel messages = new StackPanel();
    readonly ScrollViewer scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly TextBox input = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 42, MaxHeight = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 13, Padding = new Thickness(8) };
    readonly Button send = new Button { Content = Lang.L("assistant.send"), Width = 96, Height = 32, Margin = new Thickness(8, 0, 0, 0) };
    readonly TextBlock status = new TextBlock { Text = Lang.L("assistant.thinking"), FontSize = 11.5, Foreground = Brushes.Gray, Visibility = Visibility.Collapsed, Margin = new Thickness(2, 0, 0, 6) };
    bool busy;

    public AssistantChatWindow(Model m, AssistantHost h)
    {
        model = m; host = h; Title = Lang.L("assistant.chatTitle"); Width = 520; Height = 620; MinWidth = 380; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; Topmost = true; ShowInTaskbar = false;
        var root = new DockPanel { Margin = new Thickness(12) };
        scroll.Content = messages; root.Children.Add(scroll);
        var bottom = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        bottom.Children.Add(status);
        var row = new DockPanel(); DockPanel.SetDock(send, Dock.Right); row.Children.Add(send); row.Children.Add(input);
        bottom.Children.Add(row); DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);
        Content = root;
        input.KeyDown += (s, e) => { if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { SendClick(); e.Handled = true; } };
        send.Click += (s, e) => SendClick();
        input.ToolTip = Lang.L("assistant.placeholder");
        Loaded += (s, e) => { LoadHistory(); FocusInput(); };
    }

    public void FocusInput() { input.Focus(); Keyboard.Focus(input); }

    public void Receive(string text)
    {
        busy = false; send.IsEnabled = true; status.Visibility = Visibility.Collapsed;
        AddBubble(text, false); FocusInput();
    }

    void SendClick()
    {
        if (busy) return;
        string text = input.Text.Trim(); if (text.Length == 0) return;
        input.Clear(); AddBubble(text, true); busy = true; send.IsEnabled = false; status.Visibility = Visibility.Visible;
        host.SendAsk(text);
    }

    void AddBubble(string text, bool mine)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        var bubble = new Border
        {
            Child = block, CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(8, 3, 8, 3), MaxWidth = 360,
            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Background = new SolidColorBrush(mine ? Color.FromRgb(220, 233, 255) : Color.FromRgb(243, 243, 243))
        };
        messages.Children.Add(bubble);
        scroll.ScrollToEnd();
    }

    void LoadHistory()
    {
        try
        {
            string file = Path.Combine(Store.Folder, "assistant", "chat", DateTime.Now.ToString("yyyy-MM-dd") + ".log");
            if (!File.Exists(file)) return;
            var lines = new List<string>(File.ReadAllLines(file, Encoding.UTF8));
            foreach (string raw in lines)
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
