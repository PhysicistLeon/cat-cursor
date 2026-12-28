using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

/// Trusted desktop apps, their aliases, window actions and Russian app-pair automation rules.
internal sealed class AppPairs
{
    public const string Help =
        "Приложения и пары (только доверенные .exe, без аргументов, оболочки и прав администратора):\n" +
        "• приложения добавить — выбрать .exe в проводнике и подтвердить точный путь и SHA-256\n" +
        "• приложения список — доверенные приложения, имена и пути\n" +
        "• приложения переименовать <имя> в <новое имя> — задать своё имя приложения\n" +
        "• приложения удалить <имя> — отозвать доверие и удалить его правила\n" +
        "• приложения открой <имя> — запустить приложение\n" +
        "• приложения открой <имя1> и <имя2> — запустить и разложить окна рядом\n" +
        "• приложения фокус <имя> — переключиться на окно приложения\n" +
        "• приложения рядом <имя1> и <имя2> — разложить окна слева и справа\n" +
        "• приложения правило <имя1> и <имя2> — запускать второе при запуске первого\n" +
        "• когда запускаю <имя1>, запускай <имя2> — то же правило словами\n" +
        "• приложения правила — показать правила автоматического запуска\n" +
        "• приложения удали правило <имя1> и <имя2> — отозвать правило\n" +
        "• приложения не предлагать <имя1> и <имя2> — больше не предлагать эту пару\n" +
        "• приложения пространство <название>: <имя1> и <имя2> — сохранить рабочее пространство\n" +
        "• приложения собери пространство <название> — запустить и разложить окна пространства\n" +
        "• приложения пространства — список рабочих пространств\n" +
        "• приложения удали пространство <название> — удалить рабочее пространство\n" +
        "• приложения помощь — эта справка";

    const string StateFile = "app-pairs.json";
    const int RequiredPairDays = 3;
    const int MaxAliasLength = 40;
    const int MaxDaysStored = 60;
    const int ArrangeRetries = 6;

    static readonly TimeSpan PairWindow = TimeSpan.FromMinutes(2);
    static readonly TimeSpan AutoLaunchLifetime = TimeSpan.FromMinutes(2);
    static readonly Regex Spaces = new Regex(@"\s+", RegexOptions.Compiled);
    static readonly string[] PairSeparators = { " и ", " -> ", "->", "→" };
    static readonly HashSet<string> Interpreters = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "wscript", "cscript", "mshta", "conhost", "regsvr32", "rundll32",
        "python", "pythonw", "python3", "py", "node", "nodejs", "java", "javaw", "wsl", "bash", "sh",
        "explorer", "dotnet", "msbuild", "installutil", "msiexec"
    };

    public sealed class AppState
    {
        public List<AppEntry> apps = new List<AppEntry>();
        public List<PairRule> rules = new List<PairRule>();
        public List<Workspace> workspaces = new List<Workspace>();
        public List<PairObservation> pairs = new List<PairObservation>();
    }

    public sealed class AppEntry
    {
        public string alias;
        public string path;
        public string hash;
        public string process;
        public string added;
    }

    public sealed class PairRule
    {
        public string trigger;
        public string target;
    }

    public sealed class Workspace
    {
        public string name;
        public List<string> apps = new List<string>();
    }

    public sealed class PairObservation
    {
        public string first;
        public string second;
        public List<string> days = new List<string>();
        public string last;
        public bool suggested;
        public bool dismissed;
    }

    sealed class StartEvent
    {
        public string alias;
        public DateTime at;
    }

    sealed class PendingArrange
    {
        public List<string> processes;
        public int attempts;
    }

    readonly string statePath;
    readonly Action<string> notify;
    readonly Func<string, bool> confirm;
    AppState state = new AppState();
    readonly Dictionary<string, AppEntry> byAlias = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, AppEntry> byProcess = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> prevRunning = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> lastRunning = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, DateTime> autoLaunched = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
    readonly List<StartEvent> recentStarts = new List<StartEvent>();
    readonly List<PendingArrange> pendingArranges = new List<PendingArrange>();
    bool baselineDone;

    internal Func<AppEntry,bool> MatchesProcess = SameExecutable;
    internal Func<bool> CanSuggest = () => true;
    internal Action Launched;
    internal bool Trusted(string name) => byProcess.ContainsKey(name);
    internal bool OwnStart(string name) => autoLaunched.ContainsKey(name);
    static bool SameExecutable(AppEntry entry)
    {
        bool found = false;
        foreach (var process in Process.GetProcessesByName(entry.process)) using (process)
        {
            try { found |= String.Equals(process.MainModule.FileName,entry.path,StringComparison.OrdinalIgnoreCase); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        return found;
    }
    internal Func<string> PickExecutable;
    internal Func<string, string> StartProcess;
    internal Func<string, bool> FocusWindow;
    internal Func<IList<string>, string> ArrangeWindows;

    public AppPairs(string dir, Action<string> notify, Func<string, bool> confirm)
    {
        if (string.IsNullOrWhiteSpace(dir)) throw new ArgumentException("assistant data folder is required", "dir");
        string folder;
        try { folder = Path.GetFullPath(dir); }
        catch (Exception e) when (!(e is OutOfMemoryException)) { throw new ArgumentException("invalid assistant data folder: " + e.Message, "dir"); }
        if (File.Exists(folder)) throw new ArgumentException("assistant data folder path is a file", "dir");
        if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
        this.notify = notify;
        this.confirm = confirm;
        statePath = Path.Combine(folder, StateFile);
        PickExecutable = DefaultPickExecutable;
        StartProcess = DefaultStartProcess;
        FocusWindow = DefaultFocusWindow;
        ArrangeWindows = DefaultArrangeWindows;
        Load();
    }

    public static void SelfTest()
    {
        string note;
        if (!AppPairsTests.Run(out note)) throw new InvalidOperationException("AppPairs self-test failed: " + note);
    }

    // ---------------------------------------------------------------- public commands

    public string Handle(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string s = NormalizeText(text);
        if (s.Length == 0) return null;

        string natural;
        if (TryNaturalRule(s, out natural)) return natural;

        const string prefix = "приложения";
        if (s != prefix && !s.StartsWith(prefix + " ", StringComparison.Ordinal)) return null;
        string body = s.Length > prefix.Length ? s.Substring(prefix.Length).Trim() : "";
        if (body.Length == 0) return null;

        string word = body;
        int cut = body.IndexOf(' ');
        if (cut >= 0) { word = body.Substring(0, cut); body = body.Substring(cut + 1).Trim(); }
        else body = "";

        switch (word)
        {
            case "помощь":
            case "команды":
            case "help":
                return body.Length == 0 ? Help : null;
            case "добавить":
            case "добавь":
            case "доверить":
                if (body.Length == 0 || body == "приложение" || body == "программу" || body == "приложения" || body == "доверенное приложение" || body == "доверенную программу") return AddApp();
                return "Формат: приложения добавить";
            case "список":
                if (body.Length == 0 || body == "приложения" || body == "программ" || body == "приложений") return ListApps();
                if (body == "правил" || body == "правила" || body == "правило") return ListRules();
                if (body == "пространств" || body == "пространства" || body == "рабочих пространств") return ListWorkspaces();
                return null;
            case "покажи":
                if (body.Length == 0 || body == "приложения" || body == "программы" || body == "список" || body == "список приложений") return ListApps();
                if (body == "правила" || body == "правило" || body == "список правил") return ListRules();
                if (body == "пространства" || body == "пространство" || body == "рабочие пространства" || body == "список пространств") return ListWorkspaces();
                return null;
            case "правила":
                return body.Length == 0 || body == "список" ? ListRules() : null;
            case "пространства":
                return body.Length == 0 || body == "список" ? ListWorkspaces() : null;
            case "переименовать":
            case "переименуй":
                return RenameCommand(body);
            case "удали":
            case "удалить":
            case "отозвать":
            case "отзови":
            case "убери":
                return DeleteCommand(body);
            case "открой":
            case "открыть":
            case "запусти":
            case "запустить":
                return OpenCommand(body);
            case "фокус":
            case "фокусируй":
            case "фокусируйся":
            case "переключись":
            case "переключи":
            case "переключиться":
                return FocusCommand(body);
            case "рядом":
            case "разложи":
            case "расположи":
            case "размести":
                return ArrangeCommand(body);
            case "правило":
                return CreateRuleFromBody(body);
            case "не":
                if (body.StartsWith("предлагать ", StringComparison.Ordinal)) return DismissCommand(body.Substring("предлагать ".Length));
                if (body.StartsWith("предлагай ", StringComparison.Ordinal)) return DismissCommand(body.Substring("предлагай ".Length));
                return null;
            case "отклони":
            case "отклонить":
                return DismissCommand(body);
            case "пространство":
                return WorkspaceCommand(body);
            case "собери":
            case "собрать":
                if (body.StartsWith("рабочее пространство ", StringComparison.Ordinal)) return CollectWorkspaceCommand(body.Substring("рабочее пространство ".Length));
                if (body.StartsWith("пространство ", StringComparison.Ordinal)) return CollectWorkspaceCommand(body.Substring("пространство ".Length));
                return "Формат: приложения собери пространство <название>";
            default:
                return null;
        }
    }

    public void Tick(DateTime now, HashSet<string> running)
    {
        var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (running != null)
            foreach (string raw in running)
            {
                string process = NormalizeProcess(raw);
                if (process.Length > 0) current.Add(process);
            }

        ProcessPendingArranges();

        if (!baselineDone)
        {
            baselineDone = true;
            CopyRunning(current, prevRunning);
            CopyRunning(current, lastRunning);
            return;
        }

        var appeared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var goneMarkers = new List<string>();
        foreach (var marker in autoLaunched)
        {
            if (current.Contains(marker.Key)) appeared.Add(marker.Key);
            TimeSpan age = now - marker.Value;
            if (age < TimeSpan.Zero) age = TimeSpan.Zero;
            if (appeared.Contains(marker.Key) || age > AutoLaunchLifetime) goneMarkers.Add(marker.Key);
        }
        foreach (string key in goneMarkers) autoLaunched.Remove(key);

        var newly = new List<string>();
        foreach (string process in current)
            if (!prevRunning.Contains(process)) newly.Add(process);
        newly.Sort(StringComparer.OrdinalIgnoreCase);

        var userStarts = new List<AppEntry>();
        foreach (string process in newly)
        {
            if (appeared.Contains(process)) continue;
            AppEntry app;
            if (byProcess.TryGetValue(process, out app) && MatchesProcess(app) && VerifyApp(app,out _)) userStarts.Add(app);
        }

        bool changed = false;
        var previousStarts = new List<StartEvent>(recentStarts);
        foreach (AppEntry started in userStarts)
        {
            StartEvent best = null;
            foreach (StartEvent ev in previousStarts)
            {
                if (string.Equals(ev.alias, started.alias, StringComparison.OrdinalIgnoreCase)) continue;
                TimeSpan age = now - ev.at;
                if (age < TimeSpan.Zero) age = TimeSpan.Zero;
                if (age > PairWindow) continue;
                if (best == null || ev.at >= best.at) best = ev;
            }
            if (best != null)
            {
                AppEntry first;
                if (byAlias.TryGetValue(best.alias, out first) && ObservePair(first, started, now)) changed = true;
            }
        }
        foreach (AppEntry started in userStarts) recentStarts.Add(new StartEvent { alias = started.alias, at = now });
        recentStarts.RemoveAll(ev =>
        {
            TimeSpan age = now - ev.at;
            if (age < TimeSpan.Zero) age = TimeSpan.Zero;
            return age > PairWindow;
        });

        var launchedThisTick = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AppEntry started in userStarts)
        {
            foreach (PairRule rule in RulesFor(started.alias))
            {
                AppEntry target;
                if (!byAlias.TryGetValue(rule.target, out target)) continue;
                if (string.Equals(target.alias, started.alias, StringComparison.OrdinalIgnoreCase)) continue;
                if (current.Contains(target.process) || launchedThisTick.Contains(target.process) || autoLaunched.ContainsKey(target.process)) continue;
                string verifyError;
                if (!VerifyApp(target, out verifyError))
                {
                    Notify("Не удалось запустить «" + target.alias + "» по правилу «" + started.alias + "» → «" + target.alias + "»: " + verifyError);
                    continue;
                }
                string launchError = StartVerified(target);
                if (launchError != null)
                {
                    Notify("Не удалось запустить «" + target.alias + "» по правилу «" + started.alias + "» → «" + target.alias + "»: " + launchError);
                    continue;
                }
                Launched?.Invoke();
                autoLaunched[target.process] = now;
                launchedThisTick.Add(target.process);
            }
        }

        CopyRunning(current, prevRunning);
        CopyRunning(current, lastRunning);
        if (changed) Save();
    }

    // ---------------------------------------------------------------- app registry

    string AddApp()
    {
        string picked;
        try { picked = PickExecutable != null ? PickExecutable() : null; }
        catch (Exception e) when (!(e is OutOfMemoryException)) { return "Не удалось открыть выбор файла: " + e.Message; }
        if (string.IsNullOrWhiteSpace(picked)) return "Выбор отменён.";

        string full, hash, process, error;
        if (!ValidateCandidate(picked, out full, out hash, out process, out error)) return error;

        AppEntry samePath = state.apps.FirstOrDefault(a => string.Equals(a.path, full, StringComparison.OrdinalIgnoreCase));
        if (samePath != null) return "Уже добавлено: «" + samePath.alias + "» — " + samePath.path + ".";
        AppEntry sameProcess = state.apps.FirstOrDefault(a => string.Equals(a.process, process, StringComparison.OrdinalIgnoreCase));
        if (sameProcess != null)
            return "Программа с именем процесса «" + process + "» уже добавлена: «" + sameProcess.alias + "» — " + sameProcess.path + ". Разные .exe с одинаковым именем не допускаются.";

        string alias = UniqueAlias(DefaultAlias(full));
        string question = "Добавить доверенную программу?\nИмя: «" + alias + "»\nПуть: " + full + "\nSHA-256: " + hash;
        if (!Confirm(question)) return "Добавление отменено.";

        state.apps.Add(new AppEntry { alias = alias, path = full, hash = hash, process = process, added = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
        RebuildIndexes();
        Save();
        return "Доверенная программа добавлена: «" + alias + "» — " + full + " (SHA-256 " + hash.Substring(0, 16) + "…).";
    }

    string ListApps()
    {
        if (state.apps.Count == 0) return "Доверенных приложений нет. Добавьте: приложения добавить";
        var sb = new StringBuilder("Доверенные приложения:");
        foreach (AppEntry app in state.apps.OrderBy(a => a.alias, StringComparer.OrdinalIgnoreCase))
            sb.Append("\n• «").Append(app.alias).Append("» — ").Append(app.path).Append(" (SHA-256 ").Append(ShortHash(app.hash)).Append("…)");
        return sb.ToString();
    }

    string RenameCommand(string body)
    {
        if (body.Length == 0) return "Формат: приложения переименовать <имя> в <новое имя>";
        string oldAlias = null, newAlias = null;
        int search = 0;
        while (true)
        {
            int idx = body.IndexOf(" в ", search, StringComparison.Ordinal);
            if (idx < 0) break;
            string left = body.Substring(0, idx).Trim();
            if (byAlias.ContainsKey(left)) { oldAlias = left; newAlias = body.Substring(idx + 3).Trim(); break; }
            search = idx + 1;
        }
        if (oldAlias == null) return "Нет доверенного приложения в команде. Формат: приложения переименовать <имя> в <новое имя>";
        if (!IsValidAlias(newAlias)) return "Недопустимое имя приложения: «" + newAlias + "». Используйте до " + MaxAliasLength + " символов: буквы, цифры, пробел, - _ . ( )";
        if (string.Equals(oldAlias, newAlias, StringComparison.OrdinalIgnoreCase)) return "Имя не изменилось.";
        if (byAlias.ContainsKey(newAlias)) return "Имя «" + newAlias + "» уже занято.";
        AppEntry app = byAlias[oldAlias];
        app.alias = newAlias;
        ReplaceAlias(oldAlias, newAlias);
        RebuildIndexes();
        Save();
        return "Приложение «" + oldAlias + "» переименовано в «" + newAlias + "».";
    }

    string DeleteCommand(string body)
    {
        if (body.Length == 0) return "Формат: приложения удали <имя> | приложения удали правило <имя1> и <имя2> | приложения удали пространство <название>";
        if (body.StartsWith("правило ", StringComparison.Ordinal)) return RemoveRuleFromBody(body.Substring("правило ".Length));
        if (body.StartsWith("рабочее пространство ", StringComparison.Ordinal)) return DeleteWorkspaceCommand(body.Substring("рабочее пространство ".Length));
        if (body.StartsWith("пространство ", StringComparison.Ordinal)) return DeleteWorkspaceCommand(body.Substring("пространство ".Length));
        string alias = body;
        if (alias.StartsWith("приложение ", StringComparison.Ordinal)) alias = alias.Substring("приложение ".Length).Trim();
        else if (alias.StartsWith("программу ", StringComparison.Ordinal)) alias = alias.Substring("программу ".Length).Trim();
        else if (alias.StartsWith("доверие к ", StringComparison.Ordinal)) alias = alias.Substring("доверие к ".Length).Trim();
        if (!IsValidAlias(alias)) return "Неверное имя приложения. Формат: приложения удали <имя>";
        return RevokeApp(alias);
    }

    string RevokeApp(string alias)
    {
        AppEntry app;
        if (!byAlias.TryGetValue(alias, out app)) return "Нет доверенного приложения «" + alias + "». Добавьте: приложения добавить";
        if (!Confirm("Отозвать доверие к «" + app.alias + "» (" + app.path + ") и удалить его правила?")) return "Отзыв отменён.";
        state.apps.Remove(app);
        state.rules.RemoveAll(r => string.Equals(r.trigger, app.alias, StringComparison.OrdinalIgnoreCase) || string.Equals(r.target, app.alias, StringComparison.OrdinalIgnoreCase));
        foreach (Workspace ws in state.workspaces)
            ws.apps.RemoveAll(a => string.Equals(a, app.alias, StringComparison.OrdinalIgnoreCase));
        state.workspaces.RemoveAll(w => w.apps == null || w.apps.Count == 0);
        state.pairs.RemoveAll(p => string.Equals(p.first, app.alias, StringComparison.OrdinalIgnoreCase) || string.Equals(p.second, app.alias, StringComparison.OrdinalIgnoreCase));
        recentStarts.RemoveAll(ev => string.Equals(ev.alias, app.alias, StringComparison.OrdinalIgnoreCase));
        autoLaunched.Remove(app.process);
        RebuildIndexes();
        Save();
        return "Доверие отозвано: «" + app.alias + "». Правила и упоминания удалены.";
    }

    // ---------------------------------------------------------------- launch / focus / arrange

    string OpenCommand(string body)
    {
        if (body.StartsWith("рабочее пространство ", StringComparison.Ordinal)) return CollectWorkspaceCommand(body.Substring("рабочее пространство ".Length));
        if (body.StartsWith("пространство ", StringComparison.Ordinal)) return CollectWorkspaceCommand(body.Substring("пространство ".Length));

        List<string> aliases = SplitAliasList(body);
        if (aliases == null || aliases.Count == 0) return "Формат: приложения открой <имя> или приложения открой <имя1> и <имя2>";
        var entries = new List<AppEntry>();
        var missing = new List<string>();
        foreach (string alias in aliases)
        {
            if (!IsValidAlias(alias)) return "Неверное имя приложения: «" + alias + "».";
            AppEntry entry;
            if (byAlias.TryGetValue(alias, out entry))
            {
                if (!entries.Any(x => string.Equals(x.alias, entry.alias, StringComparison.OrdinalIgnoreCase))) entries.Add(entry);
            }
            else missing.Add(alias);
        }
        if (missing.Count > 0) return "Нет доверенного приложения: " + QuoteJoin(missing) + ". Сначала добавьте: приложения добавить";

        var toStart = new List<AppEntry>();
        var alreadyRunning = new List<AppEntry>();
        foreach (AppEntry entry in entries)
        {
            if (IsRunning(entry)) alreadyRunning.Add(entry);
            else toStart.Add(entry);
        }
        foreach (AppEntry entry in toStart)
        {
            string verifyError;
            if (!VerifyApp(entry, out verifyError)) return "Запуск запрещён: " + verifyError;
        }
        var started = new List<AppEntry>();
        foreach (AppEntry entry in toStart)
        {
            string error = StartVerified(entry);
            if (error != null)
            {
                string tail = started.Count > 0 ? " (запущено: " + QuoteJoin(started.Select(x => x.alias)) + ")" : "";
                return "Не удалось запустить «" + entry.alias + "»: " + error + tail;
            }
            started.Add(entry);
        }

        if (entries.Count == 1)
        {
            AppEntry one = entries[0];
            if (alreadyRunning.Count == 1)
                return TryFocus(one) ? "Уже запущено, окно активировано: «" + one.alias + "»." : "Уже запущено: «" + one.alias + "».";
            return "Запущено: «" + one.alias + "».";
        }

        List<string> processes = entries.Select(e => e.process).ToList();
        string arrangeError = RunArrange(processes);
        string verb = started.Count > 0 ? "Запущено" : "Уже запущено";
        string names = QuoteJoin(entries.Select(e => e.alias));
        if (arrangeError == null) return verb + " и разложено: " + names + ".";
        pendingArranges.Add(new PendingArrange { processes = processes, attempts = ArrangeRetries });
        return verb + ": " + names + ". Окна разложу, когда они появятся.";
    }

    string FocusCommand(string body)
    {
        if (body.StartsWith("на ", StringComparison.Ordinal)) body = body.Substring("на ".Length).Trim();
        if (body.Length == 0 || !IsValidAlias(body)) return "Формат: приложения фокус <имя>";
        AppEntry app;
        if (!byAlias.TryGetValue(body, out app)) return "Нет доверенного приложения «" + body + "». Добавьте: приложения добавить";
        return TryFocus(app) ? "Окно активировано: «" + app.alias + "»." : "Не удалось найти окно «" + app.alias + "» (приложение запущено?).";
    }

    string ArrangeCommand(string body)
    {
        if (body.StartsWith("окна ", StringComparison.Ordinal)) body = body.Substring("окна ".Length).Trim();
        List<string> aliases = SplitAliasList(body);
        if (aliases == null || aliases.Count < 2) return "Формат: приложения рядом <имя1> и <имя2>";
        var entries = new List<AppEntry>();
        var missing = new List<string>();
        foreach (string alias in aliases)
        {
            if (!IsValidAlias(alias)) return "Неверное имя приложения: «" + alias + "».";
            AppEntry entry;
            if (byAlias.TryGetValue(alias, out entry))
            {
                if (!entries.Any(x => string.Equals(x.alias, entry.alias, StringComparison.OrdinalIgnoreCase))) entries.Add(entry);
            }
            else missing.Add(alias);
        }
        if (missing.Count > 0) return "Нет доверенного приложения: " + QuoteJoin(missing) + ".";
        if (entries.Count < 2) return "Нужны два разных приложения.";
        string error = RunArrange(entries.Select(e => e.process).ToList());
        if (error != null) return "Не удалось разложить окна: " + error;
        return "Окна разложены: " + QuoteJoin(entries.Select(e => e.alias)) + ".";
    }

    bool TryFocus(AppEntry app)
    {
        try { return FocusWindow != null && FocusWindow(app.process); }
        catch { return false; }
    }

    string RunArrange(IList<string> processes)
    {
        try
        {
            if (ArrangeWindows == null) return "Раскладка окон недоступна.";
            return ArrangeWindows(processes);
        }
        catch (Exception e) when (!(e is OutOfMemoryException)) { return e.GetType().Name + ": " + e.Message; }
    }

    void ProcessPendingArranges()
    {
        for (int i = pendingArranges.Count - 1; i >= 0; i--)
        {
            PendingArrange pending = pendingArranges[i];
            string error = RunArrange(pending.processes);
            if (error == null) pendingArranges.RemoveAt(i);
            else if (--pending.attempts <= 0) pendingArranges.RemoveAt(i);
        }
    }

    // ---------------------------------------------------------------- rules and learning

    bool TryNaturalRule(string s, out string response)
    {
        response = null;
        string prefix = null;
        if (s.StartsWith("когда запускаю ", StringComparison.Ordinal)) prefix = "когда запускаю ";
        else if (s.StartsWith("когда я запускаю ", StringComparison.Ordinal)) prefix = "когда я запускаю ";
        if (prefix == null) return false;
        string format = "Формат: когда запускаю <имя1>, запускай <имя2>";
        int comma = s.IndexOfAny(new[] { ',', ';' });
        if (comma < 0) { response = format; return true; }
        string left = s.Substring(prefix.Length, comma - prefix.Length).Trim();
        string right = s.Substring(comma + 1).Trim();
        const string launch = "запускай ";
        if (!right.StartsWith(launch, StringComparison.Ordinal)) { response = format; return true; }
        string target = right.Substring(launch.Length).Trim();
        if (left.Length == 0 || target.Length == 0) { response = format; return true; }
        response = CreateRuleFlow(left, target);
        return true;
    }

    string CreateRuleFromBody(string body)
    {
        string first, second;
        if (!TryParsePair(body, out first, out second)) return "Формат: приложения правило <имя1> и <имя2> (запускать второе при запуске первого)";
        return CreateRuleFlow(first, second);
    }

    bool WouldCycle(string first,string second)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remaining = new Stack<string>(); remaining.Push(second);
        while (remaining.Count != 0)
        {
            string next = remaining.Pop();
            if (string.Equals(first,next,StringComparison.OrdinalIgnoreCase)) return true;
            if (seen.Add(next)) foreach (var edge in RulesFor(next)) remaining.Push(edge.target);
        }
        return false;
    }
    string CreateRuleFlow(string firstAlias, string secondAlias)
    {
        if (!IsValidAlias(firstAlias) || !IsValidAlias(secondAlias)) return "Неверное имя приложения.";
        AppEntry first, second;
        if (!byAlias.TryGetValue(firstAlias, out first)) return "Нет доверенного приложения «" + firstAlias + "». Сначала добавьте: приложения добавить";
        if (!byAlias.TryGetValue(secondAlias, out second)) return "Нет доверенного приложения «" + secondAlias + "».";
        if (string.Equals(first.alias, second.alias, StringComparison.OrdinalIgnoreCase)) return "Нельзя связать приложение само с собой.";
        if (FindRule(first.alias, second.alias) != null) return "Такое правило уже есть: «" + first.alias + "» → «" + second.alias + "».";
        if (WouldCycle(first.alias,second.alias)) return "Нельзя создать правило-цикл.";
        if (!Confirm("Создать правило: при запуске «" + first.alias + "» запускать «" + second.alias + "»?\n" + first.path + " → " + second.path))
        {
            PairObservation denied = EnsureObs(first.alias, second.alias);
            denied.suggested = true;
            denied.dismissed = true;
            Save();
            return "Правило не создано.";
        }
        state.rules.Add(new PairRule { trigger = first.alias, target = second.alias });
        PairObservation obs = FindObs(first.alias, second.alias);
        if (obs != null) { obs.suggested = true; obs.dismissed = false; }
        Save();
        return "Правило создано: «" + first.alias + "» → «" + second.alias + "».";
    }

    string ListRules()
    {
        if (state.rules.Count == 0) return "Автоматических правил нет. Создайте: приложения правило <имя1> и <имя2>";
        var sb = new StringBuilder("Правила приложений:");
        foreach (PairRule rule in state.rules)
        {
            string a = byAlias.ContainsKey(rule.trigger) ? byAlias[rule.trigger].alias : rule.trigger;
            string b = byAlias.ContainsKey(rule.target) ? byAlias[rule.target].alias : rule.target;
            sb.Append("\n• «").Append(a).Append("» → «").Append(b).Append("»");
        }
        return sb.ToString();
    }

    string RemoveRuleFromBody(string body)
    {
        string first, second;
        if (!TryParsePair(body, out first, out second)) return "Формат: приложения удали правило <имя1> и <имя2>";
        PairRule rule = FindRule(first, second);
        if (rule == null) return "Такого правила нет: «" + first + "» → «" + second + "».";
        string a = byAlias.ContainsKey(first) ? byAlias[first].alias : first;
        string b = byAlias.ContainsKey(second) ? byAlias[second].alias : second;
        if (!Confirm("Удалить правило: при запуске «" + a + "» запускать «" + b + "»?")) return "Удаление правила отменено.";
        state.rules.Remove(rule);
        PairObservation obs = EnsureObs(a, b);
        obs.suggested = true;
        obs.dismissed = true;
        Save();
        return "Правило удалено: «" + a + "» → «" + b + "».";
    }

    string DismissCommand(string body)
    {
        if (body.StartsWith("пару ", StringComparison.Ordinal)) body = body.Substring("пару ".Length).Trim();
        string first, second;
        if (!TryParsePair(body, out first, out second)) return "Формат: приложения не предлагать <имя1> и <имя2>";
        var missing = new List<string>();
        if (!byAlias.ContainsKey(first)) missing.Add(first);
        if (!byAlias.ContainsKey(second)) missing.Add(second);
        if (missing.Count > 0) return "Нет доверенного приложения: " + QuoteJoin(missing) + ".";
        string a = byAlias[first].alias, b = byAlias[second].alias;
        foreach (PairObservation obs in new[] { EnsureObs(a, b), EnsureObs(b, a) })
        {
            obs.suggested = true;
            obs.dismissed = true;
            obs.days.Clear();
        }
        Save();
        return "Больше не буду предлагать пару «" + a + "» и «" + b + "».";
    }

    bool ObservePair(AppEntry first, AppEntry second, DateTime now)
    {
        if (first == null || second == null || string.Equals(first.alias, second.alias, StringComparison.OrdinalIgnoreCase)) return false;
        if (HasAnyRuleBetween(first.alias, second.alias)) return false;
        PairObservation obs = FindObs(first.alias, second.alias);
        if (obs != null && (obs.dismissed || obs.suggested)) return false;
        if (obs == null)
        {
            obs = new PairObservation { first = first.alias, second = second.alias, days = new List<string>(), last = "" };
            state.pairs.Add(obs);
        }
        if (obs.days == null) obs.days = new List<string>();
        string day = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        bool changed = false;
        if (!obs.days.Contains(day))
        {
            obs.days.Add(day);
            obs.days.Sort(StringComparer.Ordinal);
            if (obs.days.Count > MaxDaysStored) obs.days.RemoveRange(0, obs.days.Count - MaxDaysStored);
            changed = true;
        }
        if (!string.Equals(obs.last, day, StringComparison.Ordinal)) { obs.last = day; changed = true; }
        if (obs.days.Count >= RequiredPairDays && !obs.suggested && !obs.dismissed && !WouldCycle(first.alias, second.alias) && CanSuggest())
        {
            string question = "Вы часто запускаете «" + first.alias + "» и «" + second.alias + "» вместе (" + obs.days.Count + " дн.). Создать постоянное правило: при запуске «" + first.alias + "» запускать «" + second.alias + "»?";
            if (Confirm(question + "\n" + first.path + " → " + second.path))
            {
                obs.suggested = true;
                obs.dismissed = false;
                if (FindRule(first.alias, second.alias) == null) state.rules.Add(new PairRule { trigger = first.alias, target = second.alias });
                Notify("Правило создано: «" + first.alias + "» → «" + second.alias + "».");
            }
            else
            {
                obs.suggested = true;
                obs.dismissed = true;
            }
            changed = true;
        }
        return changed;
    }

    // ---------------------------------------------------------------- workspaces

    string WorkspaceCommand(string body)
    {
        string format = "Формат: приложения пространство <название>: <имя1> и <имя2>";
        if (body.Length == 0) return format;
        int colon = body.IndexOf(':');
        if (colon <= 0) return format;
        string name = body.Substring(0, colon).Trim();
        if (!IsValidWorkspaceName(name)) return "Недопустимое название рабочего пространства: до " + MaxAliasLength + " символов, буквы, цифры, пробел, - _ . ( )";
        string listPart = body.Substring(colon + 1).Trim();
        List<string> aliases = SplitAliasList(listPart);
        if (aliases == null || aliases.Count == 0) return format;
        var entries = new List<AppEntry>();
        var missing = new List<string>();
        foreach (string alias in aliases)
        {
            if (!IsValidAlias(alias)) return "Неверное имя приложения: «" + alias + "».";
            AppEntry entry;
            if (byAlias.TryGetValue(alias, out entry))
            {
                if (!entries.Any(x => string.Equals(x.alias, entry.alias, StringComparison.OrdinalIgnoreCase))) entries.Add(entry);
            }
            else missing.Add(alias);
        }
        if (missing.Count > 0) return "Нет доверенного приложения: " + QuoteJoin(missing) + ". Сначала добавьте: приложения добавить";
        Workspace workspace = FindWorkspace(name);
        if (workspace == null)
        {
            workspace = new Workspace { name = name, apps = new List<string>() };
            state.workspaces.Add(workspace);
        }
        workspace.name = name;
        workspace.apps = entries.Select(e => e.alias).ToList();
        Save();
        return "Рабочее пространство «" + name + "» сохранено: " + QuoteJoin(entries.Select(e => e.alias)) + ".";
    }

    string ListWorkspaces()
    {
        if (state.workspaces.Count == 0) return "Рабочих пространств нет. Сохраните: приложения пространство <название>: <имя1> и <имя2>";
        var sb = new StringBuilder("Рабочие пространства:");
        foreach (Workspace workspace in state.workspaces.OrderBy(w => w.name, StringComparer.OrdinalIgnoreCase))
        {
            var display = new List<string>();
            foreach (string alias in workspace.apps)
                if (byAlias.ContainsKey(alias)) display.Add(byAlias[alias].alias);
            sb.Append("\n• «").Append(workspace.name).Append("»: ").Append(display.Count == 0 ? "(пусто)" : QuoteJoin(display));
        }
        return sb.ToString();
    }

    string CollectWorkspaceCommand(string rawName)
    {
        string name = NormalizeText(rawName);
        if (name.Length == 0) return "Формат: приложения собери пространство <название>";
        Workspace workspace = FindWorkspace(name);
        if (workspace == null) return "Нет рабочего пространства «" + name + "». Сохраните: приложения пространство <название>: <имя1> и <имя2>";
        var entries = new List<AppEntry>();
        foreach (string alias in workspace.apps)
        {
            AppEntry entry;
            if (byAlias.TryGetValue(alias, out entry)) entries.Add(entry);
        }
        if (entries.Count == 0) return "В рабочем пространстве «" + name + "» нет доступных приложений.";
        var toStart = entries.Where(e => !IsRunning(e)).ToList();
        foreach (AppEntry entry in toStart)
        {
            string verifyError;
            if (!VerifyApp(entry, out verifyError)) return "Запуск запрещён: " + verifyError;
        }
        foreach (AppEntry entry in toStart)
        {
            string error = StartVerified(entry);
            if (error != null) return "Не удалось запустить «" + entry.alias + "»: " + error;
        }
        List<string> processes = entries.Select(e => e.process).ToList();
        string arrangeError = RunArrange(processes);
        string names = QuoteJoin(entries.Select(e => e.alias));
        if (arrangeError == null) return "Рабочее пространство «" + name + "» собрано: " + names + ".";
        pendingArranges.Add(new PendingArrange { processes = processes, attempts = ArrangeRetries });
        return "Рабочее пространство «" + name + "» запущено: " + names + ". Окна разложу, когда они появятся.";
    }

    string DeleteWorkspaceCommand(string rawName)
    {
        string name = NormalizeText(rawName);
        if (name.Length == 0) return "Формат: приложения удали пространство <название>";
        Workspace workspace = FindWorkspace(name);
        if (workspace == null) return "Нет рабочего пространства «" + name + "».";
        state.workspaces.Remove(workspace);
        Save();
        return "Рабочее пространство удалено: «" + name + "».";
    }

    // ---------------------------------------------------------------- validation and app identity

    bool ValidateCandidate(string raw, out string full, out string hash, out string process, out string error)
    {
        full = null; hash = null; process = null; error = null;
        string rawPath = (raw ?? "").Trim().Trim('"');
        if (rawPath.Length == 0) { error = "Файл не выбран."; return false; }
        if (!Path.IsPathRooted(rawPath)) { error = "Нужен полный путь к файлу: " + rawPath; return false; }
        try { full = Path.GetFullPath(rawPath); }
        catch (Exception e) when (!(e is OutOfMemoryException)) { error = "Недопустимый путь: " + rawPath; return false; }
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) { error = "Сетевые и служебные пути запрещены: " + full; return false; }
        if (!string.Equals(Path.GetExtension(full), ".exe", StringComparison.OrdinalIgnoreCase)) { error = "Можно добавить только программу с расширением .exe: " + full; return false; }
        if (IsSystemPath(full)) { error = "Системные папки Windows запрещены: " + full; return false; }
        if (!File.Exists(full)) { error = "Файл не найден: " + full; return false; }
        try
        {
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) { error = "Символические ссылки запрещены: " + full; return false; }
        }
        catch (Exception e) when (!(e is OutOfMemoryException)) { error = "Нет доступа к файлу: " + e.Message; return false; }

        process = NormalizeProcess(Path.GetFileNameWithoutExtension(full));
        if (process.Length == 0) { error = "Не удалось определить имя программы: " + full; return false; }
        if (IsInterpreterProcess(process)) { error = "Интерпретаторы и командные оболочки запрещены: " + Path.GetFileName(full); return false; }
        string selfExe = CurrentExePath();
        string selfProcess = CurrentProcessName();
        if (!string.IsNullOrEmpty(selfExe) && string.Equals(full, selfExe, StringComparison.OrdinalIgnoreCase)) { error = "Нельзя добавить саму программу-помощника: " + full; return false; }
        if (!string.IsNullOrEmpty(selfProcess) && string.Equals(process, selfProcess, StringComparison.OrdinalIgnoreCase)) { error = "Нельзя добавить процесс помощника: " + Path.GetFileName(full); return false; }

        try { hash = Sha256(full); }
        catch (Exception e) when (!(e is OutOfMemoryException)) { error = "Не удалось прочитать файл: " + e.Message; return false; }
        return true;
    }

    bool VerifyApp(AppEntry app, out string error)
    {
        error = null;
        if (app == null) { error = "Приложение не найдено."; return false; }
        string full = app.path;
        if (string.IsNullOrWhiteSpace(full) || !File.Exists(full)) { error = "Файл не найден: " + full; return false; }
        if (IsSystemPath(full)) { error = "Системные папки Windows запрещены: " + full; return false; }
        string selfExe = CurrentExePath();
        if (!string.IsNullOrEmpty(selfExe) && string.Equals(full, selfExe, StringComparison.OrdinalIgnoreCase)) { error = "Нельзя запускать саму программу-помощника: " + full; return false; }
        if (IsInterpreterProcess(app.process) || IsInterpreterProcess(NormalizeProcess(Path.GetFileNameWithoutExtension(full)))) { error = "Интерпретаторы и командные оболочки запрещены: " + Path.GetFileName(full); return false; }
        try
        {
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) { error = "Файл является символической ссылкой: " + full; return false; }
            string actual = Sha256(full);
            if (!string.Equals(actual, app.hash, StringComparison.OrdinalIgnoreCase))
            {
                error = "Файл изменился, SHA-256 не совпадает с закреплённым: " + full;
                return false;
            }
        }
        catch (Exception e) when (!(e is OutOfMemoryException)) { error = "Не удалось проверить файл: " + e.Message; return false; }
        return true;
    }

    static string DefaultAlias(string path)
    {
        string stem = NormalizeText(Path.GetFileNameWithoutExtension(path));
        var sb = new StringBuilder();
        foreach (char c in stem)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.') sb.Append(c);
            else sb.Append(' ');
        }
        string alias = Spaces.Replace(sb.ToString(), " ").Trim();
        if (alias.Length > 32) alias = alias.Substring(0, 32).Trim();
        if (alias.Length == 0 || alias == "и") alias = "app";
        while (alias.Contains(" и ")) alias = alias.Replace(" и ", " и_");
        return alias;
    }

    string UniqueAlias(string baseAlias)
    {
        if (!byAlias.ContainsKey(baseAlias) && IsValidAlias(baseAlias)) return baseAlias;
        for (int i = 2; i < 100; i++)
        {
            string candidate = baseAlias + i.ToString(CultureInfo.InvariantCulture);
            if (!byAlias.ContainsKey(candidate) && IsValidAlias(candidate)) return candidate;
        }
        return "app" + Guid.NewGuid().ToString("N").Substring(0, 6);
    }

    static bool IsValidAlias(string alias)
    {
        if (string.IsNullOrEmpty(alias) || alias.Length > MaxAliasLength) return false;
        if (alias == "и" || alias.Contains(" и ") || alias.Contains("->") || alias.Contains("→")) return false;
        foreach (char c in alias)
            if (!(char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '.' || c == '(' || c == ')')) return false;
        return true;
    }

    static bool IsValidWorkspaceName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxAliasLength) return false;
        foreach (char c in name)
            if (!(char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '.' || c == '(' || c == ')')) return false;
        return true;
    }

    // ---------------------------------------------------------------- persistence

    void Load()
    {
        state = new AppState();
        try
        {
            if (File.Exists(statePath))
            {
                var info = new FileInfo(statePath);
                if (info.Length > 0 && info.Length <= 2 * 1024 * 1024)
                {
                    var js = new JavaScriptSerializer();
                    AppState loaded = js.Deserialize<AppState>(File.ReadAllText(statePath, Encoding.UTF8));
                    if (loaded != null) state = loaded;
                }
            }
        }
        catch (Exception e) when (!(e is OutOfMemoryException)) { state = new AppState(); }
        Sanitize();
        RebuildIndexes();
    }

    void Save()
    {
        try
        {
            var js = new JavaScriptSerializer();
            string temp = statePath + ".tmp";
            File.WriteAllText(temp, js.Serialize(state), new UTF8Encoding(false));
            if (File.Exists(statePath)) File.Replace(temp, statePath, null);
            else File.Move(temp, statePath);
        }
        catch (Exception e) when (!(e is OutOfMemoryException))
        {
            try { if (File.Exists(statePath + ".tmp")) File.Delete(statePath + ".tmp"); } catch { }
            Notify("Не удалось сохранить данные приложений: " + e.Message);
        }
    }

    void Sanitize()
    {
        if (state == null) state = new AppState();
        if (state.apps == null) state.apps = new List<AppEntry>();
        if (state.rules == null) state.rules = new List<PairRule>();
        if (state.workspaces == null) state.workspaces = new List<Workspace>();
        if (state.pairs == null) state.pairs = new List<PairObservation>();

        var apps = new List<AppEntry>();
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var processes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AppEntry a in state.apps)
        {
            if (a == null) continue;
            string alias = NormalizeText(a.alias ?? "");
            string path = null;
            try { if (!string.IsNullOrWhiteSpace(a.path) && Path.IsPathRooted(a.path)) path = Path.GetFullPath(a.path); }
            catch (Exception e) when (!(e is OutOfMemoryException)) { path = null; }
            string hash = (a.hash ?? "").Trim().ToUpperInvariant();
            if (!IsValidAlias(alias) || path == null || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (IsSystemPath(path) || hash.Length != 64 || !IsHex(hash)) continue;
            string process = NormalizeProcess(path);
            if (process.Length == 0 || IsInterpreterProcess(process)) continue;
            if (!aliases.Add(alias) || !paths.Add(path) || !processes.Add(process)) continue;
            a.alias = alias; a.path = path; a.hash = hash; a.process = process;
            if (a.added == null) a.added = "";
            apps.Add(a);
        }
        state.apps = apps;

        var rules = new List<PairRule>();
        var ruleKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PairRule r in state.rules)
        {
            if (r == null) continue;
            string trigger = NormalizeText(r.trigger ?? "");
            string target = NormalizeText(r.target ?? "");
            if (!aliases.Contains(trigger) || !aliases.Contains(target)) continue;
            if (string.Equals(trigger, target, StringComparison.OrdinalIgnoreCase)) continue;
            if (!ruleKeys.Add(trigger + "\u0001" + target)) continue;
            r.trigger = trigger; r.target = target;
            rules.Add(r);
        }
        state.rules = rules;

        var workspaces = new List<Workspace>();
        var workspaceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Workspace w in state.workspaces)
        {
            if (w == null) continue;
            string name = NormalizeText(w.name ?? "");
            if (!IsValidWorkspaceName(name) || !workspaceNames.Add(name)) continue;
            var list = new List<string>();
            if (w.apps != null)
                foreach (string raw in w.apps)
                {
                    string alias = NormalizeText(raw ?? "");
                    if (aliases.Contains(alias) && !list.Any(x => string.Equals(x, alias, StringComparison.OrdinalIgnoreCase))) list.Add(alias);
                }
            if (list.Count == 0) continue;
            w.name = name; w.apps = list;
            workspaces.Add(w);
        }
        state.workspaces = workspaces;

        var pairs = new List<PairObservation>();
        var pairKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PairObservation p in state.pairs)
        {
            if (p == null) continue;
            string first = NormalizeText(p.first ?? "");
            string second = NormalizeText(p.second ?? "");
            if (!aliases.Contains(first) || !aliases.Contains(second)) continue;
            if (string.Equals(first, second, StringComparison.OrdinalIgnoreCase)) continue;
            if (!pairKeys.Add(first + "\u0001" + second)) continue;
            var days = new List<string>();
            if (p.days != null)
                foreach (string d in p.days)
                {
                    DateTime parsed;
                    if (!string.IsNullOrEmpty(d) && DateTime.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed) && !days.Contains(d)) days.Add(d);
                }
            days.Sort(StringComparer.Ordinal);
            if (days.Count > MaxDaysStored) days.RemoveRange(0, days.Count - MaxDaysStored);
            p.first = first; p.second = second; p.days = days;
            if (p.last == null) p.last = "";
            pairs.Add(p);
        }
        state.pairs = pairs;
    }

    void RebuildIndexes()
    {
        byAlias.Clear();
        byProcess.Clear();
        foreach (AppEntry app in state.apps)
        {
            byAlias[app.alias] = app;
            byProcess[app.process] = app;
        }
    }

    void ReplaceAlias(string oldAlias, string newAlias)
    {
        foreach (PairRule rule in state.rules)
        {
            if (string.Equals(rule.trigger, oldAlias, StringComparison.OrdinalIgnoreCase)) rule.trigger = newAlias;
            if (string.Equals(rule.target, oldAlias, StringComparison.OrdinalIgnoreCase)) rule.target = newAlias;
        }
        var seenRules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        state.rules = state.rules
            .Where(r => !string.Equals(r.trigger, r.target, StringComparison.OrdinalIgnoreCase))
            .Where(r => seenRules.Add(r.trigger + "\u0001" + r.target))
            .ToList();
        foreach (Workspace workspace in state.workspaces)
        {
            var next = new List<string>();
            foreach (string alias in workspace.apps)
            {
                string value = string.Equals(alias, oldAlias, StringComparison.OrdinalIgnoreCase) ? newAlias : alias;
                if (!next.Any(x => string.Equals(x, value, StringComparison.OrdinalIgnoreCase))) next.Add(value);
            }
            workspace.apps = next;
        }
        foreach (PairObservation pair in state.pairs)
        {
            if (string.Equals(pair.first, oldAlias, StringComparison.OrdinalIgnoreCase)) pair.first = newAlias;
            if (string.Equals(pair.second, oldAlias, StringComparison.OrdinalIgnoreCase)) pair.second = newAlias;
        }
        var merged = new List<PairObservation>();
        foreach (PairObservation pair in state.pairs)
        {
            if (string.Equals(pair.first, pair.second, StringComparison.OrdinalIgnoreCase)) continue;
            PairObservation existing = merged.FirstOrDefault(x => string.Equals(x.first, pair.first, StringComparison.OrdinalIgnoreCase) && string.Equals(x.second, pair.second, StringComparison.OrdinalIgnoreCase));
            if (existing == null) { merged.Add(pair); continue; }
            if (pair.days != null)
                foreach (string day in pair.days)
                    if (!existing.days.Contains(day)) existing.days.Add(day);
            existing.suggested |= pair.suggested;
            existing.dismissed |= pair.dismissed;
        }
        state.pairs = merged;
        foreach (StartEvent ev in recentStarts)
            if (string.Equals(ev.alias, oldAlias, StringComparison.OrdinalIgnoreCase)) ev.alias = newAlias;
    }

    // ---------------------------------------------------------------- helpers

    static bool IsRunningState(HashSet<string> set, string process)
    {
        return set != null && process != null && set.Contains(process);
    }

    bool IsRunning(AppEntry app)
    {
        return app != null && IsRunningState(lastRunning, app.process);
    }

    void CopyRunning(HashSet<string> source, HashSet<string> target)
    {
        target.Clear();
        foreach (string process in source) target.Add(process);
    }

    static void NotifyState(Action<string> callback, string text)
    {
        if (callback == null) return;
        try { callback(text); } catch { }
    }

    void Notify(string text) { NotifyState(notify, text); }

    bool Confirm(string question)
    {
        if (confirm == null) return false;
        try { return confirm(question); }
        catch { return false; }
    }

    string StartVerified(AppEntry app)
    {
        try {
            using (var file = File.Open(app.path,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                if (!VerifyApp(app, out string reason)) return reason;
                var error = StartProcess != null ? StartProcess(app.path) : "Запуск недоступен.";
                if (error == null) autoLaunched[app.process] = DateTime.Now;
                return error;
            }
        }
        catch (Exception e) when (!(e is OutOfMemoryException)) { return e.GetType().Name + ": " + e.Message; }
    }

    IEnumerable<PairRule> RulesFor(string trigger)
    {
        foreach (PairRule rule in state.rules)
            if (string.Equals(rule.trigger, trigger, StringComparison.OrdinalIgnoreCase)) yield return rule;
    }

    PairRule FindRule(string trigger, string target)
    {
        foreach (PairRule rule in state.rules)
            if (string.Equals(rule.trigger, trigger, StringComparison.OrdinalIgnoreCase) && string.Equals(rule.target, target, StringComparison.OrdinalIgnoreCase)) return rule;
        return null;
    }

    bool HasAnyRuleBetween(string first, string second)
    {
        return FindRule(first, second) != null || FindRule(second, first) != null;
    }

    PairObservation FindObs(string first, string second)
    {
        foreach (PairObservation obs in state.pairs)
            if (string.Equals(obs.first, first, StringComparison.OrdinalIgnoreCase) && string.Equals(obs.second, second, StringComparison.OrdinalIgnoreCase)) return obs;
        return null;
    }

    PairObservation EnsureObs(string first, string second)
    {
        PairObservation obs = FindObs(first, second);
        if (obs == null)
        {
            obs = new PairObservation { first = first, second = second, days = new List<string>(), last = "" };
            state.pairs.Add(obs);
        }
        if (obs.days == null) obs.days = new List<string>();
        return obs;
    }

    Workspace FindWorkspace(string name)
    {
        string normalized = NormalizeText(name);
        foreach (Workspace workspace in state.workspaces)
            if (string.Equals(workspace.name, normalized, StringComparison.OrdinalIgnoreCase)) return workspace;
        return null;
    }

    static string NormalizeText(string text)
    {
        if (text == null) return "";
        string s = text.Trim().TrimStart('\uFEFF');
        s = Spaces.Replace(s, " ").Trim();
        return s.Replace('ё', 'е').Replace('Ё', 'Е').ToLowerInvariant();
    }

    static string NormalizeProcess(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        string s = name.Trim();
        int slash = s.LastIndexOfAny(new[] { '\\', '/' });
        if (slash >= 0) s = s.Substring(slash + 1);
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 4);
        return s.ToLowerInvariant();
    }

    static string Sha256(string path)
    {
        using (var sha = SHA256.Create())
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
    }

    static bool IsInterpreterProcess(string process)
    {
        if (string.IsNullOrEmpty(process)) return false;
        if (Interpreters.Contains(process)) return true;
        if (process.StartsWith("python", StringComparison.OrdinalIgnoreCase)) return true;
        if (process.StartsWith("powershell", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static bool IsHex(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text)
            if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f'))) return false;
        return true;
    }

    static bool IsSystemPath(string full)
    {
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrEmpty(win) && StartsWithFolder(full, win)) return true;
        string sys = Environment.SystemDirectory;
        if (!string.IsNullOrEmpty(sys) && StartsWithFolder(full, sys)) return true;
        return false;
    }

    static bool StartsWithFolder(string full, string folder)
    {
        try
        {
            string prefix = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
            return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    static string CurrentExePath()
    {
        try
        {
            using (Process process = Process.GetCurrentProcess())
                return process.MainModule != null ? process.MainModule.FileName : null;
        }
        catch { return null; }
    }

    static string CurrentProcessName()
    {
        try
        {
            using (Process process = Process.GetCurrentProcess())
                return NormalizeProcess(process.ProcessName);
        }
        catch { return ""; }
    }

    static bool TryParsePair(string body, out string first, out string second)
    {
        first = null; second = null;
        if (string.IsNullOrWhiteSpace(body)) return false;
        foreach (string separator in PairSeparators)
        {
            int idx = body.IndexOf(separator, StringComparison.Ordinal);
            if (idx <= 0) continue;
            string left = body.Substring(0, idx).Trim();
            string right = body.Substring(idx + separator.Length).Trim();
            if (left.Length > 0 && right.Length > 0)
            {
                first = left; second = right;
                return true;
            }
        }
        return false;
    }

    static List<string> SplitAliasList(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        string text = Spaces.Replace(body.Replace(",", " и "), " ").Trim();
        string[] parts = text.Split(new[] { " и " }, StringSplitOptions.RemoveEmptyEntries);
        var list = new List<string>();
        foreach (string raw in parts)
        {
            string alias = raw.Trim();
            if (alias.Length > 0 && !list.Any(x => string.Equals(x, alias, StringComparison.OrdinalIgnoreCase))) list.Add(alias);
        }
        return list.Count == 0 ? null : list;
    }

    static string QuoteJoin(IEnumerable<string> names)
    {
        return string.Join(", ", names.Select(n => "«" + n + "»"));
    }

    static string ShortHash(string hash)
    {
        if (string.IsNullOrEmpty(hash)) return "";
        return hash.Length <= 16 ? hash : hash.Substring(0, 16);
    }

    // ---------------------------------------------------------------- OS integration (defaults)

    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern bool MoveWindow(IntPtr hWnd, int x, int y, int width, int height, bool repaint);

    static string DefaultPickExecutable()
    {
        using (var dialog = new System.Windows.Forms.OpenFileDialog())
        {
            dialog.Title = "Выберите доверенную программу";
            dialog.Filter = "Программы (*.exe)|*.exe";
            dialog.CheckFileExists = true;
            dialog.CheckPathExists = true;
            dialog.Multiselect = false;
            dialog.DereferenceLinks = false;
            return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dialog.FileName : null;
        }
    }

    static string DefaultStartProcess(string path)
    {
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = path,
                Arguments = "",
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(path) ?? "",
                CreateNoWindow = false,
                WindowStyle = ProcessWindowStyle.Normal
            };
            Process.Start(info);
            return null;
        }
        catch (Exception e) when (!(e is OutOfMemoryException)) { return e.Message; }
    }

    static bool DefaultFocusWindow(string processName)
    {
        IntPtr handle = FindMainWindow(processName);
        if (handle == IntPtr.Zero) return false;
        ShowWindow(handle, 9);
        SetForegroundWindow(handle);
        return true;
    }

    static string DefaultArrangeWindows(IList<string> processNames)
    {
        if (processNames == null || processNames.Count == 0) return "Нет окон для раскладки.";
        var handles = new List<IntPtr>();
        foreach (string process in processNames)
        {
            IntPtr handle = FindMainWindow(process);
            if (handle == IntPtr.Zero) return "Окно не найдено: «" + process + "».";
            handles.Add(handle);
        }
        System.Drawing.Rectangle area;
        try
        {
            System.Windows.Forms.Screen screen = System.Windows.Forms.Screen.PrimaryScreen;
            area = screen != null ? screen.WorkingArea : System.Windows.Forms.SystemInformation.WorkingArea;
        }
        catch { area = new System.Drawing.Rectangle(0, 0, 1024, 768); }
        if (area.Width <= 0 || area.Height <= 0) area = new System.Drawing.Rectangle(0, 0, 1024, 768);
        int count = handles.Count;
        int column = Math.Max(200, area.Width / count);
        for (int i = 0; i < count; i++)
        {
            int x = area.Left + i * column;
            int width = i == count - 1 ? Math.Max(1, area.Right - x) : column;
            MoveWindow(handles[i], x, area.Top, width, area.Height, true);
        }
        return null;
    }

    static IntPtr FindMainWindow(string processName)
    {
        Process[] processes;
        try { processes = Process.GetProcessesByName(processName); }
        catch { return IntPtr.Zero; }
        try
        {
            foreach (Process process in processes)
            {
                try { if (process.MainWindowHandle != IntPtr.Zero) return process.MainWindowHandle; }
                catch { }
            }
            return IntPtr.Zero;
        }
        finally
        {
            foreach (Process process in processes)
            {
                try { process.Dispose(); } catch { }
            }
        }
    }
}
