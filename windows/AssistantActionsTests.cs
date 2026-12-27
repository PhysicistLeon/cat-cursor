using System;
using System.Collections.Generic;

/// Validation checks for the host action whitelist. No action is executed here.
static class AssistantActionsTests
{
    static Dictionary<string, object> Action(string tool, object args)
    {
        return new Dictionary<string, object> { { "tool", tool }, { "args", args } };
    }

    static Dictionary<string, object> Args(params object[] pairs)
    {
        var d = new Dictionary<string, object>();
        for (int i = 0; i + 1 < pairs.Length; i += 2) d[(string)pairs[i]] = pairs[i + 1];
        return d;
    }

    public static bool Run(out string note)
    {
        var failures = new List<string>();
        int passed = 0, total = 0;
        void Check(string name, bool ok) { total++; if (ok) passed++; else failures.Add(name); }
        string err;

        Check("unknown tool rejected", !AssistantActions.Validate(Action("shell.run", Args()), out err) && err.Contains("unsupported tool"));
        Check("missing action rejected", !AssistantActions.Validate(null, out err));

        Check("setTheme rejects invalid mode", !AssistantActions.Validate(Action("windows.setTheme", Args("mode", "blue")), out err));
        Check("setTheme rejects missing args", !AssistantActions.Validate(Action("windows.setTheme", null), out err));
        Check("setTheme accepts dark", AssistantActions.Validate(Action("windows.setTheme", Args("mode", "dark")), out err));
        Check("setTheme accepts light", AssistantActions.Validate(Action("windows.setTheme", Args("mode", "light")), out err));

        Check("setVolume rejects loud", !AssistantActions.Validate(Action("windows.setVolume", Args("level", "loud")), out err));
        Check("setVolume rejects -1", !AssistantActions.Validate(Action("windows.setVolume", Args("level", -1)), out err));
        Check("setVolume rejects 101", !AssistantActions.Validate(Action("windows.setVolume", Args("level", 101)), out err));
        bool volumeRange = true;
        for (int level = 0; level <= 100; level++) if (!AssistantActions.Validate(Action("windows.setVolume", Args("level", level)), out err)) volumeRange = false;
        Check("setVolume accepts 0..100", volumeRange);

        Check("setBrightness rejects -1", !AssistantActions.Validate(Action("windows.setBrightness", Args("level", -1)), out err));
        Check("setBrightness rejects 101", !AssistantActions.Validate(Action("windows.setBrightness", Args("level", 101)), out err));
        Check("setBrightness rejects non-numeric", !AssistantActions.Validate(Action("windows.setBrightness", Args("level", "bright")), out err));
        Check("setBrightness accepts 0", AssistantActions.Validate(Action("windows.setBrightness", Args("level", 0)), out err));
        Check("setBrightness accepts 100", AssistantActions.Validate(Action("windows.setBrightness", Args("level", 100)), out err));

        Check("notify rejects empty text", !AssistantActions.Validate(Action("windows.notify", Args("text", "")), out err));
        Check("notify rejects whitespace text", !AssistantActions.Validate(Action("windows.notify", Args("text", "   ")), out err));
        Check("notify accepts text", AssistantActions.Validate(Action("windows.notify", Args("text", "Tea is ready")), out err));
        Check("notify accepts text and title", AssistantActions.Validate(Action("windows.notify", Args("text", "Tea is ready", "title", "Cat")), out err));

        note = passed + "/" + total + " passed" + (failures.Count > 0 ? "; failed: " + string.Join(", ", failures) : "");
        return passed == total;
    }
}
