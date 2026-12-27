using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32;

/// Whitelisted actions the host may execute on behalf of the assistant.
static class AssistantActions
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

    public static bool TryExecute(object raw, out string error)
    {
        error = "";
        try
        {
            var action = raw as Dictionary<string, object>;
            if (action == null) { error = "invalid action"; return false; }
            string tool = action.ContainsKey("tool") ? Convert.ToString(action["tool"]) : "";
            if (tool != "windows.setTheme") { error = "unsupported tool: " + tool; return false; }
            var args = action.ContainsKey("args") ? action["args"] as Dictionary<string, object> : null;
            string mode = args != null && args.ContainsKey("mode") ? Convert.ToString(args["mode"]) : "";
            if (mode != "dark" && mode != "light") { error = "invalid theme mode"; return false; }
            SetTheme(mode == "light");
            return true;
        }
        catch (Exception e) { error = e.GetType().Name + ": " + e.Message; return false; }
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
}
