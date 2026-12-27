using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

static class Store
{
    /// Tests set CATCURSOR_DIR and get their own settings, so they never touch the real ones.
    public static readonly string Folder = Environment.GetEnvironmentVariable("CATCURSOR_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cat Cursor");
    static Store() { Directory.CreateDirectory(Folder); }
    public static void Write(string name, object o)
    {
        string p = Path.Combine(Folder, name), t = p + ".new";
        File.WriteAllText(t, new JavaScriptSerializer().Serialize(o));
        if (File.Exists(p)) File.Replace(t, p, null); else File.Move(t, p);
    }
}

sealed class Settings
{
    public string selected = "midnight", language = "", look = "yarn", toy = "yarn";       // no language follows the computer
    public AiChoice automaticModel, previousModel;
    public bool useAutomatic;
    public string assistantUrl = "http://127.0.0.1:8080/v1", assistantModel = "qwen4-35b-a3b-gguf-iq4xs", assistantKey = "local";
    public string assistantOffer = "";
    public bool proactive = true;
    public bool enabled = true, hidePointer = true, showDot = true, hideTyping = true, naps = true, quietFullscreen = true, quietSystem = true, pauseBattery = true, pauseIdle = true, breakReminder = true, assistant = false, assistantScreen = true, sounds = true;
    public double size = 72, opacity = 1, messageSize = 1.4, soundVolume = 0.5;
    public int breakAfter = 25, breakReset = 1, pauseAfter = 2, assistantEvery = 5;
    public List<string> disabledSounds = new List<string>(), disabledVariants = new List<string>();
    public Dictionary<string, string> customSounds = new Dictionary<string, string>();
}

sealed class Model
{
    public Settings set = new Settings();
    /// The chosen design, for drawings that don't know the model.
    public static volatile bool Red = true;
    public static string Accent => Red ? "C23A54" : "E5B437";
    public void Dress(string look) { set.look = look; Red = look != "parts"; SaveSoon(); }
    public readonly List<Style> custom = new List<Style>();
    volatile Style now = Style.Builtins[0];
    public Style Current => now;                    // the cat's thread reads this, so a style is replaced, never changed in place
    public event Action Changed;                    // the style, or the list of styles
    public event Action Toggled, Spoke;             // Spoke: another language was chosen
    Timer saving;

    public Model()
    {
        var js = new JavaScriptSerializer(); string s = Path.Combine(Store.Folder, "settings.json"), l = Path.Combine(Store.Folder, "styles.json");
        try { if (File.Exists(s)) set = js.Deserialize<Settings>(File.ReadAllText(s)) ?? set; } catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is IOException) { }
        set.size = Math.Max(36, Math.Min(150, set.size)); set.opacity = Math.Max(0.3, Math.Min(1, set.opacity)); set.messageSize = Math.Max(0.75, Math.Min(2.5, set.messageSize)); set.soundVolume = Math.Max(0.05, Math.Min(1, set.soundVolume));
        set.breakAfter = Math.Max(5, Math.Min(180, set.breakAfter)); set.breakReset = Math.Max(1, Math.Min(10, set.breakReset)); set.pauseAfter = Math.Max(1, Math.Min(60, set.pauseAfter));
        set.assistantEvery = Math.Max(1, Math.Min(60, set.assistantEvery));
        if (set.assistantUrl == null) set.assistantUrl = ""; if (string.IsNullOrWhiteSpace(set.assistantUrl)) set.assistantUrl = "http://127.0.0.1:8080/v1";
        if (string.IsNullOrWhiteSpace(set.assistantModel)) set.assistantModel = "qwen4-35b-a3b-gguf-iq4xs";
        if (set.assistantKey == null) set.assistantKey = "local";
        if (set.disabledSounds == null) set.disabledSounds = new List<string>();
        if (set.disabledVariants == null) set.disabledVariants = new List<string>();
        if (set.customSounds == null) set.customSounds = new Dictionary<string, string>();
        Lang.Use(set.language); Red = set.look != "parts";
        try { if (File.Exists(l)) custom.AddRange(js.Deserialize<List<Dictionary<string, object>>>(File.ReadAllText(l)).Select(Style.FromJson)); }
        catch (Exception e) when (!(e is OutOfMemoryException)) { custom.Clear(); try { File.Copy(l, Path.Combine(Store.Folder, "styles-unreadable-" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".json")); } catch (IOException) { } }
        now = Find();
    }
    Style Find() => custom.Concat(Style.Builtins).FirstOrDefault(x => x.id == set.selected) ?? Style.Builtins[0];
    public IEnumerable<Style> All => Style.Builtins.Concat(custom);
    void Touch() { now = Find(); SaveSoon(); Changed?.Invoke(); }
    public void Select(string id) { set.selected = id; Touch(); }

    /// Changing a built-in style makes a copy first, so the originals always stay.
    public void Edit(Action<Style> change)
    {
        var old = now; var s = old.Copy(); change(s);
        if (s.Key == old.Key) return;
        if (s.IsBuiltin) { s.id = NewId(); if (s.name == old.name) s.name = Lang.L("edit.copyName", "name", old.Title); custom.Add(s); set.selected = s.id; }
        else { int i = custom.FindIndex(x => x.id == s.id); if (i < 0) return; custom[i] = s; }
        Touch();
    }
    static string NewId() => Guid.NewGuid().ToString().ToUpperInvariant();
    public void Add(Style s) { custom.Add(s); Select(s.id); }
    public void Duplicate() { var s = now.Copy(); s.id = NewId(); s.name = CopyName(now.Title); Add(s); }
    /// "My Fox", and not "My My Fox" for a copy of a copy.
    public static string CopyName(string n)
    {
        var around = Lang.L("edit.copyName").Split(new[] { "{name}" }, StringSplitOptions.None); string a = around[0], b = around[around.Length - 1];
        return (a + b) != "" && n.StartsWith(a, StringComparison.Ordinal) && n.EndsWith(b, StringComparison.Ordinal) && n.Length > a.Length + b.Length ? n : Lang.L("edit.copyName", "name", n);
    }
    public void Speak(string id) { set.language = id; Lang.Use(id); SaveSoon(); Spoke?.Invoke(); }
    public void Remove(Style s) { custom.RemoveAll(x => x.id == s.id); if (set.selected == s.id) set.selected = "midnight"; Touch(); }
    public void UsePicture(string file) { string n = NewId() + Path.GetExtension(file); File.Copy(file, Path.Combine(Store.Folder, n)); Edit(s => { s.animal = Animal.picture; s.imageFile = n; }); }

    public void Toggle(bool on) { if (set.enabled == on) return; set.enabled = on; SaveSoon(); Toggled?.Invoke(); }
    public void ApplySettings(Settings s)
    {
        if (s == null) return;
        s.size = Math.Max(36, Math.Min(150, s.size)); s.opacity = Math.Max(0.3, Math.Min(1, s.opacity)); s.messageSize = Math.Max(0.75, Math.Min(2.5, s.messageSize)); s.soundVolume = Math.Max(0.05, Math.Min(1, s.soundVolume));
        s.breakAfter = Math.Max(5, Math.Min(180, s.breakAfter)); s.breakReset = Math.Max(1, Math.Min(10, s.breakReset)); s.pauseAfter = Math.Max(1, Math.Min(60, s.pauseAfter)); s.assistantEvery = Math.Max(1, Math.Min(60, s.assistantEvery));
        if (s.disabledSounds == null) s.disabledSounds = new List<string>(); if (s.disabledVariants == null) s.disabledVariants = new List<string>(); if (s.customSounds == null) s.customSounds = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(s.assistantUrl)) s.assistantUrl = "http://127.0.0.1:8080/v1"; if (string.IsNullOrWhiteSpace(s.assistantModel)) s.assistantModel = "qwen4-35b-a3b-gguf-iq4xs"; if (s.assistantKey == null) s.assistantKey = "local";
        if (s.selected == null || s.selected == Style.Builtins[0].id) { }
        set = s; Red = set.look != "parts"; Lang.Use(set.language ?? "");
        if (!All.Any(x => x.id == set.selected)) set.selected = Style.Builtins[0].id;
        now = Find();
        Save(); Spoke?.Invoke(); Changed?.Invoke(); Toggled?.Invoke();
    }
    static string ColorHex(object value)
    {
        string h = Convert.ToString(value ?? "").Trim().Replace("#", "");
        if (System.Text.RegularExpressions.Regex.IsMatch(h, "^[0-9A-Fa-f]{6}$")) return h.ToUpperInvariant();
        switch (h.ToLowerInvariant())
        {
            case "red": case "красный": case "красная": return "D8392F";
            case "green": case "зелёный": case "зеленый": case "зелёная": case "зеленая": return "00A651";
            case "blue": case "синий": case "синяя": return "3E8EDE";
            case "yellow": case "жёлтый": case "желтый": return "E5B437";
            case "white": case "белый": return "FFFFFF";
            case "black": case "чёрный": case "черный": return "050505";
            case "pink": case "розовый": return "F08CA0";
            case "orange": case "оранжевый": return "F08C2E";
            case "purple": case "фиолетовый": return "8E4FD0";
            default: return null;
        }
    }
    static double Number(object v, double lo, double hi, double fallback)
    {
        try { return Math.Max(lo, Math.Min(hi, Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture))); } catch { return fallback; }
    }

    /// Applies a validated settings/style patch produced by the assistant. Unknown fields are ignored.
    public void ApplyAssistantPatch(Dictionary<string, object> settings, Dictionary<string, object> style)
    {
        bool touched = false;
        if (style != null && style.Count > 0)
        {
            Edit(s =>
            {
                foreach (var kv in style)
                {
                    string key = (kv.Key ?? "").ToLowerInvariant(); object v = kv.Value;
                    switch (key)
                    {
                        case "accessory":
                            string a = Convert.ToString(v ?? "").Trim().ToLowerInvariant();
                            if (a.StartsWith("santa") || a.Contains("шапк")) s.accessory = Accessory.santa;
                            else if (a.Contains("collar") || a.Contains("ошейник")) s.accessory = Accessory.collar;
                            else if (a.Contains("bow") || a.Contains("бант")) s.accessory = Accessory.bow;
                            else if (a == "none" || a.Contains("ничего")) s.accessory = Accessory.none;
                            break;
                        case "accessorycolor": case "fur": case "fur2": case "eye": case "pupil": case "outline": case "inner": case "accent":
                            string hex = ColorHex(v); if (hex != null) typeof(Style).GetField(key == "accessorycolor" ? "accessoryColor" : key).SetValue(s, hex); break;
                        case "word": if (v != null) { string w = Convert.ToString(v).Trim(); if (w.Length > 10) w = w.Substring(0, 10); if (w.Length > 0) s.word = w; } break;
                        case "pattern": if (Enum.TryParse(Convert.ToString(v), true, out Pattern p) && Enum.IsDefined(typeof(Pattern), p)) s.pattern = p; break;
                        case "pupilsize": s.pupilSize = (float)Number(v, 0.3, 0.95, s.pupilSize); break;
                        case "eyesize": s.eyeSize = (float)Number(v, 0.6, 1.4, s.eyeSize); break;
                        case "outlinewidth": s.outlineWidth = (float)Number(v, 0, 2, s.outlineWidth); break;
                        case "chub": s.chub = (float)Number(v, 0.8, 1.35, s.chub); break;
                        case "head": s.head = (float)Number(v, 0.8, 1.25, s.head); break;
                        case "ears": s.ears = (float)Number(v, 0.5, 1.5, s.ears); break;
                        case "tail": s.tail = (float)Number(v, 0.4, 1.3, s.tail); break;
                        case "fluff": s.fluff = (float)Number(v, 0.8, 3, s.fluff); break;
                    }
                }
            });
            touched = true;
        }
        if (settings != null && settings.Count > 0)
        {
            foreach (var kv in settings)
            {
                string key = (kv.Key ?? "").ToLowerInvariant(); object v = kv.Value;
                switch (key)
                {
                    case "size": set.size = Number(v, 36, 150, set.size); break;
                    case "opacity": set.opacity = Number(v, 0.3, 1, set.opacity); break;
                    case "messagesize": set.messageSize = Number(v, 0.75, 2.5, set.messageSize); break;
                    case "soundvolume": set.soundVolume = Number(v, 0.05, 1, set.soundVolume); break;
                    case "sounds": try { set.sounds = Convert.ToBoolean(v); } catch { } break;
                    case "toy": if (Enum.TryParse(Convert.ToString(v), true, out Plaything t) && Enum.IsDefined(typeof(Plaything), t)) set.toy = t.ToString(); break;
                    case "quietfullscreen": try { set.quietFullscreen = Convert.ToBoolean(v); } catch { } break;
                    case "quietsystem": try { set.quietSystem = Convert.ToBoolean(v); } catch { } break;
                    case "pausebattery": try { set.pauseBattery = Convert.ToBoolean(v); } catch { } break;
                    case "pauseidle": try { set.pauseIdle = Convert.ToBoolean(v); } catch { } break;
                    case "pauseafter": set.pauseAfter = (int)Number(v, 1, 60, set.pauseAfter); break;
                    case "breakreminder": try { set.breakReminder = Convert.ToBoolean(v); } catch { } break;
                    case "breakafter": set.breakAfter = (int)Number(v, 5, 180, set.breakAfter); break;
                    case "breakreset": set.breakReset = (int)Number(v, 1, 10, set.breakReset); break;
                    case "naps": try { set.naps = Convert.ToBoolean(v); } catch { } break;
                    case "hidetyping": try { set.hideTyping = Convert.ToBoolean(v); } catch { } break;
                }
            }
            touched = true;
        }
        if (!touched) return;
        Save(); Changed?.Invoke();
    }

    public bool SoundEnabled(string family) => !set.disabledSounds.Contains(family);
    public bool VariantEnabled(string variant) => !set.disabledVariants.Contains(variant);
    public string CustomSoundPath(string key) => set.customSounds.TryGetValue(key, out var n) ? Path.Combine(Store.Folder, n) : null;
    public void SetSoundEnabled(string family, bool on)
    {
        if (on) set.disabledSounds.Remove(family); else if (!set.disabledSounds.Contains(family)) set.disabledSounds.Add(family);
        SaveSoon();
    }
    public void SetVariantEnabled(string variant, bool on)
    {
        if (on) set.disabledVariants.Remove(variant); else if (!set.disabledVariants.Contains(variant)) set.disabledVariants.Add(variant);
        SaveSoon();
    }
    public void UseSound(string key, string file)
    {
        Sounds.ValidateWav(file);
        string name = "sound-" + Guid.NewGuid().ToString("N") + ".wav";
        File.Copy(file, Path.Combine(Store.Folder, name));
        set.customSounds[key] = name; set.disabledVariants.Remove(key); set.disabledSounds.Remove(key); SaveSoon(); PreviewVariant(key);
    }
    public void ClearSound(string key) { if (set.customSounds.Remove(key)) SaveSoon(); }
    public void PreviewFamily(string family)
    {
        var all = Sounds.Families.TryGetValue(family, out var list) ? list : new[] { family };
        var enabled = all.Where(VariantEnabled).ToArray();
        string variant = Sounds.Pick(family, enabled.Length > 0 ? enabled : all);
        if (variant != null) PreviewVariant(variant);
    }
    public void PreviewVariant(string variant)
    {
        var path = CustomSoundPath(variant);
        Sounds.Preview(variant, path != null && File.Exists(path) ? path : null, set.soundVolume);
    }
    public void Sound(Act a)
    {
        if (!set.sounds) return;
        string family = Sounds.Name(a, now.animal); if (family == null || !SoundEnabled(family) || PolicyState.Mutes(family)) return;
        var all = Sounds.Families.TryGetValue(family, out var list) ? list : new[] { family };
        var enabled = all.Where(VariantEnabled).ToArray();
        if (enabled.Length == 0) return;
        string variant = Sounds.Pick(family, enabled); if (variant == null) return;
        var path = CustomSoundPath(variant);
        Sounds.Play(family, variant, path != null && File.Exists(path) ? path : null, set.soundVolume);
    }

    public void SaveSoon() { if (saving == null) saving = new Timer(_ => Save()); saving.Change(400, Timeout.Infinite); }
    public void Save()
    {
        lock (custom) try { Store.Write("settings.json", set); Store.Write("styles.json", custom.ToArray().Select(s => s.ToJson()).ToArray()); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }        // disk full or locked: try again at the next change
    }

    const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public bool AtLogin
    {
        get { using (var k = Registry.CurrentUser.OpenSubKey(Run)) return k?.GetValue("Cat Cursor") is string s && s.IndexOf(Program.Exe, StringComparison.OrdinalIgnoreCase) >= 0; }
        set { using (var k = Registry.CurrentUser.CreateSubKey(Run)) if (value) k.SetValue("Cat Cursor", "\"" + Program.Exe + "\" --background"); else k.DeleteValue("Cat Cursor", false); }
    }
}
