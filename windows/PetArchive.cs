using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

/// A single .catcursor file with the pet, custom styles, custom assets and settings.
static class PetArchive
{
    const string Format = "catcursor-pet";
    const int Version = 1;
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

    public static void Export(Model model, string path)
    {
        var files = new Dictionary<string, string>();
        void AddAsset(string name)
        {
            if (string.IsNullOrEmpty(name) || files.ContainsKey(name)) return;
            string source = Path.Combine(Store.Folder, name);
            if (File.Exists(source)) files[name] = "assets/" + files.Count + "-" + Path.GetFileName(name);
        }
        if (model.set.customSounds != null) foreach (string name in model.set.customSounds.Values) AddAsset(name);
        foreach (Style s in model.custom) AddAsset(s.imageFile);
        AddAsset(model.Current.imageFile);

        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var pair in files)
            {
                string source = Path.Combine(Store.Folder, pair.Key);
                var entry = zip.CreateEntry(pair.Value, CompressionLevel.Optimal);
                using (var output = entry.Open()) using (var input = File.OpenRead(source)) input.CopyTo(output);
            }
            var manifest = new Dictionary<string, object>
            {
                { "format", Format }, { "version", Version }, { "created", DateTime.UtcNow.ToString("o") },
                { "settings", model.set }, { "style", model.Current.ToJson() },
                { "custom", model.custom.Select(x => x.ToJson()).ToArray() }, { "files", files }
            };
            var manifestEntry = zip.CreateEntry("pet.json", CompressionLevel.Optimal);
            using (var writer = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(false))) writer.Write(Json.Serialize(manifest));
        }
    }

    public static void Import(Model model, string path)
    {
        Dictionary<string, object> manifest;
        var map = new Dictionary<string, string>();
        using (var zip = ZipFile.OpenRead(path))
        {
            var entry = zip.GetEntry("pet.json") ?? throw new InvalidDataException("pet");
            using (var reader = new StreamReader(entry.Open(), Encoding.UTF8)) manifest = Json.Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
            if (manifest == null || !(manifest.ContainsKey("format") && (manifest["format"] as string) == Format) || !manifest.ContainsKey("version") || Convert.ToInt32(manifest["version"]) != Version) throw new InvalidDataException("pet");
            if (manifest.TryGetValue("files", out var rawFiles) && rawFiles is Dictionary<string, object> files)
            {
                foreach (var pair in files)
                {
                    string entryName = pair.Value as string;
                    if (string.IsNullOrEmpty(entryName) || !entryName.StartsWith("assets/", StringComparison.Ordinal)) continue;
                    string leaf = entryName.Substring("assets/".Length);
                    if (leaf.Contains("/") || leaf.Contains("\\") || leaf.Contains("..")) continue;
                    var asset = zip.GetEntry(entryName); if (asset == null) continue;
                    string ext = Path.GetExtension(leaf); if (ext.Length > 12) ext = "";
                    string importedName = "import-" + Guid.NewGuid().ToString("N") + ext;
                    using (var input = asset.Open()) using (var output = File.Create(Path.Combine(Store.Folder, importedName))) input.CopyTo(output);
                    map[pair.Key] = importedName;
                }
            }
        }
        string Remap(string name) => !string.IsNullOrEmpty(name) && map.TryGetValue(name, out var changed) ? changed : name;
        var imported = new List<Style>();
        if (manifest.TryGetValue("custom", out var rawCustom) && rawCustom is object[] custom)
            foreach (var item in custom) if (item is Dictionary<string, object> d) try { imported.Add(Style.FromJson(d)); } catch (ArgumentException) { }
        if (manifest.TryGetValue("style", out var rawStyle) && rawStyle is Dictionary<string, object> currentJson)
            try { imported.Add(Style.FromJson(currentJson)); } catch (ArgumentException) { }

        foreach (Style s in imported)
        {
            s.imageFile = Remap(s.imageFile);
            bool builtin = Style.Builtins.Any(b => b.id == s.id);
            if (builtin) continue;
            int existing = model.custom.FindIndex(x => x.id == s.id);
            if (existing >= 0) model.custom[existing] = s; else model.custom.Add(s);
        }
        string importedSelected = manifest.TryGetValue("style", out var st) && st is Dictionary<string, object> sd ? sd.TryGetValue("id", out var sid) ? sid as string : null : null;
        Settings next = null;
        if (manifest.TryGetValue("settings", out var rawSettings) && rawSettings is Dictionary<string, object> settings)
            try { next = Json.Deserialize<Settings>(Json.Serialize(settings)); } catch (ArgumentException) { }
        if (next != null)
        {
            if (next.customSounds != null) foreach (string key in next.customSounds.Keys.ToArray()) next.customSounds[key] = Remap(next.customSounds[key]);
            model.ApplySettings(next);
        }
        string want = importedSelected ?? next?.selected;
        if (!string.IsNullOrEmpty(want) && model.All.Any(x => x.id == want)) model.set.selected = want;
        if (!model.All.Any(x => x.id == model.set.selected)) model.set.selected = Style.Builtins[0].id;
        model.Select(model.set.selected);
        model.Save();
    }
}
