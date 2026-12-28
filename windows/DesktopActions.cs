using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

// Authorize only validated host tools. A plugin can request a known step but cannot grant it.
internal sealed class DesktopActions
{
    internal const string Help = "система тема тёмная\nсистема тема светлая\nсистема громкость 30\nсистема яркость 60\nсистема разрешения\nсистема сброс\n\nРазовые изменения требуют подтверждения. Сохранённое решение относится к конкретному шагу сценария и его параметрам.";
    readonly Func<string,bool> ask;
    readonly string path;
    readonly JavaScriptSerializer json = new JavaScriptSerializer();
    Dictionary<string,bool> decisions;

    internal DesktopActions(string dir, Func<string,bool> confirm)
    {
        ask = confirm; path = Path.Combine(dir,"desktop-decisions.json");
        decisions = (File.Exists(path) ? json.Deserialize<Dictionary<string,bool>>(File.ReadAllText(path)) : null) ?? new Dictionary<string,bool>();
    }
    internal bool Authorize(string id, Dictionary<string,object> action)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(char.IsControl) || !AssistantActions.Validate(action,out _)) return false;
        var key = json.Serialize(new { step = id, tool = action["tool"], args = action["args"] });
        if (key.Length > 1200) return false;
        if (decisions.TryGetValue(key,out bool yes)) return yes;
        if (decisions.Count >= 100) return false;
        yes = ask("Разрешить автоматическое повторение этого шага с указанными параметрами?\n" + key + "\nРешение можно сбросить в разделе Windows.");
        var copy = new Dictionary<string,bool>(decisions) { [key] = yes };
        Save(copy); return yes;
    }
    void Save(Dictionary<string,bool> next)
    {
        File.WriteAllText(path+".new",json.Serialize(next));
        if (File.Exists(path)) File.Replace(path+".new",path,null); else File.Move(path+".new",path);
        decisions = next;
    }
    internal string Handle(string input)
    {
        var parts = input.Trim().ToLowerInvariant().Replace('ё','е').Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts[0] != "система") return null;
        if (parts.Length == 2 && parts[1] == "разрешения") return decisions.Count == 0 ? "Решений пока нет." : string.Join("\n",decisions.Select(p=>(p.Value ? "Да: " : "Нет: ")+p.Key));
        if (parts.Length == 2 && parts[1] == "сброс") {
            if (!ask("Сбросить решения для всех автоматических действий Windows?")) return "Отменено.";
            Save(new Dictionary<string,bool>()); return "Решения сброшены.";
        }
        if (parts.Length != 3) return Help;
        string tool; var args = new Dictionary<string,object>();
        if (parts[1] == "тема" && (parts[2] == "темная" || parts[2] == "светлая")) {
            tool = "windows.setTheme"; args["mode"] = parts[2] == "темная" ? "dark" : "light";
        } else if ((parts[1] == "яркость" || parts[1] == "громкость") && int.TryParse(parts[2],out int level)) {
            tool = parts[1] == "яркость" ? "windows.setBrightness" : "windows.setVolume"; args["level"] = level;
        } else return Help;
        var action = new Dictionary<string,object> { ["tool"] = tool, ["args"] = args };
        if (!AssistantActions.Validate(action,out _)) return "Укажи целое число от 0 до 100.";
        if (!ask("Выполнить один раз?\n" + string.Join(" ",parts))) return "Отменено.";
        return AssistantActions.TryExecute(action,out string error) ? "Готово." : "Не удалось выполнить: " + error;
    }
}
