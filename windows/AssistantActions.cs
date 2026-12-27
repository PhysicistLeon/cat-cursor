using System;
using System.Collections.Generic;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

/// Whitelisted actions the host may execute on behalf of the assistant.
static class AssistantActions
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

    /// Checks the tool name and arguments without touching the system.
    public static bool Validate(Dictionary<string, object> action, out string error)
    {
        error = "";
        if (action == null) { error = "invalid action"; return false; }
        string tool = action.ContainsKey("tool") ? Convert.ToString(action["tool"]) : "";
        var args = action.ContainsKey("args") ? action["args"] as Dictionary<string, object> : null;
        switch (tool)
        {
            case "windows.setTheme":
                string mode = Mode(args);
                if (mode != "dark" && mode != "light") { error = "invalid theme mode"; return false; }
                return true;
            case "windows.setVolume":
                if (!TryLevel(args, out _)) { error = "invalid volume level"; return false; }
                return true;
            case "windows.setBrightness":
                if (!TryLevel(args, out _)) { error = "invalid brightness level"; return false; }
                return true;
            case "windows.notify":
                if (NotifyText(args) == null) { error = "invalid notification text"; return false; }
                return true;
            default:
                error = "unsupported tool: " + tool; return false;
        }
    }

    public static bool TryExecute(object raw, out string error)
    {
        error = "";
        try
        {
            var action = raw as Dictionary<string, object>;
            if (!Validate(action, out error)) return false;
            string tool = Convert.ToString(action["tool"]);
            var args = action["args"] as Dictionary<string, object>;
            switch (tool)
            {
                case "windows.setTheme":
                    SetTheme(Mode(args) == "light");
                    return true;
                case "windows.setVolume":
                    if (!TryLevel(args, out int volume)) { error = "invalid volume level"; return false; }
                    if (!SystemVolume.Write(volume / 100f)) { error = "cannot set system volume"; return false; }
                    return true;
                case "windows.setBrightness":
                    if (!TryLevel(args, out int brightness)) { error = "invalid brightness level"; return false; }
                    return SetBrightness(brightness, out error);
                case "windows.notify":
                    Notify(NotifyTitle(args), NotifyText(args));
                    return true;
                default:
                    error = "unsupported tool: " + tool; return false;
            }
        }
        catch (Exception e) { error = e.GetType().Name + ": " + e.Message; return false; }
    }

    static string Mode(Dictionary<string, object> args)
    {
        return args != null && args.ContainsKey("mode") ? Convert.ToString(args["mode"]) : "";
    }

    static string NotifyText(Dictionary<string, object> args)
    {
        if (args == null || !args.ContainsKey("text")) return null;
        string text = args["text"] as string;
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    static string NotifyTitle(Dictionary<string, object> args)
    {
        if (args == null || !args.ContainsKey("title")) return "";
        return Convert.ToString(args["title"]) ?? "";
    }

    static bool TryLevel(Dictionary<string, object> args, out int level)
    {
        level = 0;
        if (args == null || !args.ContainsKey("level")) return false;
        object raw = args["level"];
        if (raw == null || raw is string || raw is bool) return false;
        double value;
        try { value = Convert.ToDouble(raw, CultureInfo.InvariantCulture); }
        catch { return false; }
        if (double.IsNaN(value) || double.IsInfinity(value) || value != Math.Floor(value) || value < 0 || value > 100) return false;
        level = (int)value;
        return true;
    }

    static void SetTheme(bool light)
    {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
        {
            if (key == null) throw new InvalidOperationException("Cannot open Windows theme settings");
            int value = light ? 1 : 0;
            key.SetValue("AppsUseLightTheme", value, RegistryValueKind.DWord);
            key.SetValue("SystemUsesLightTheme", value, RegistryValueKind.DWord);
        }
        SendMessageTimeout(new IntPtr(0xffff), 0x001A, IntPtr.Zero, "ImmersiveColorSet", 0x0002, 200, out _);
    }

    static bool SetBrightness(int level, out string error)
    {
        error = "";
        try
        {
            var scope = new ManagementScope(@"root\WMI");
            scope.Connect();
            var query = new ObjectQuery("SELECT * FROM WmiMonitorBrightnessMethods");
            using (var searcher = new ManagementObjectSearcher(scope, query))
            using (var monitors = searcher.Get())
            {
                bool found = false;
                foreach (ManagementObject monitor in monitors)
                {
                    using (monitor)
                    {
                        monitor.InvokeMethod("WmiSetBrightness", new object[] { (uint)0, (byte)level });
                        found = true;
                    }
                }
                if (!found) { error = "brightness control is not available on this display"; return false; }
            }
            return true;
        }
        catch (Exception e)
        {
            error = "brightness control is not available: " + e.Message;
            return false;
        }
    }

    static void Notify(string title, string text)
    {
        if (string.IsNullOrWhiteSpace(title)) title = "Cat Cursor";
        Action show = () =>
        {
            var icon = new NotifyIcon { Icon = System.Drawing.SystemIcons.Information, Visible = true };
            icon.ShowBalloonTip(4000, title, text, ToolTipIcon.Info);
            new System.Threading.Timer(_ =>
            {
                var app = System.Windows.Application.Current;
                Action close = () => { icon.Visible = false; icon.Dispose(); };
                if (app != null && app.Dispatcher != null && !app.Dispatcher.CheckAccess()) app.Dispatcher.BeginInvoke(close);
                else close();
            }, null, 6000, Timeout.Infinite);
        };
        var current = System.Windows.Application.Current;
        if (current != null && current.Dispatcher != null && !current.Dispatcher.CheckAccess()) current.Dispatcher.BeginInvoke(show);
        else show();
    }
}
