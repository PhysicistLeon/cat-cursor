using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Threading;

// Only UI-originated input reaches Handle. No plugin response or page content is a command.
internal sealed class Companion
{
    internal sealed class Feature
    {
        internal string Id, Title, Help;
        internal Func<string,string> Handle;
        internal Action<DateTime, HashSet<string>> Tick;
    }
    internal readonly List<Feature> Features = new List<Feature>();
    readonly HashSet<string> enabled = new HashSet<string>(StringComparer.Ordinal);
    readonly Queue<string> messages = new Queue<string>();
    readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    readonly string dir, policy, journal;
    AppPairs apps;
    DesktopActions desktop;
    internal void ApplyAutomatic(string step, Dictionary<string,object> action)
    {
        if (!AssistantActions.Validate(action,out _)) return;
        dispatcher.BeginInvoke(new Action(() => {
            if (busy || Paused || !Enabled("system") || !SuggestionsAllowed() || quiet()) return;
            busy = true;
            try {
                if (desktop == null) desktop = new DesktopActions(dir,prompt => Confirm("system",prompt));
                if (!desktop.Authorize(step,action) || Paused || !Enabled("system")) return;
                Audit("system", AssistantActions.TryExecute(action,out _) ? "шаг выполнен" : "ошибка выполнения");
            } catch (Exception e) { Audit("system",e.GetType().Name); }
            finally { busy = false; }
        }));
    }
    AppDiscovery discovery;
    readonly Func<string,bool> ask;
    readonly Action<string> say;
    readonly Func<bool> quiet;
    readonly DispatcherTimer timer;
    bool busy;
    DateTime nextSpeech, nextSuggestion;
    internal Func<bool> SuggestionsAllowed = () => true;
    internal bool CanSuggest()
    {
        if (quiet() || !SuggestionsAllowed() || DateTime.UtcNow < nextSuggestion) return false;
        nextSuggestion = DateTime.UtcNow.AddMinutes(30);
        return true;
    }
    internal event Action Changed;
    internal string Inbox { get; private set; } = "";
    volatile bool paused;
    internal bool Paused => paused;
    internal bool Enabled(string id) => enabled.Contains(id);
    internal string Exclusions => Path.Combine(dir,"excluded-apps.txt");
    internal string Journal => File.Exists(journal) ? string.Join("\n", File.ReadLines(journal).Reverse().Take(60)) : "Событий пока нет.";

    internal Companion(string path, Func<string,bool> confirm, Action<string> show, Func<bool> silent)
    {
        dir = path; ask = confirm; say = show; quiet = silent;
        policy = Path.Combine(dir, "permissions.txt"); journal = Path.Combine(dir, "actions.log");
        try { if (File.Exists(policy)) enabled.UnionWith(File.ReadAllLines(policy)); }
        catch (IOException) { enabled.Clear(); }
        catch (UnauthorizedAccessException) { enabled.Clear(); }
        paused = enabled.Contains("pause");
        Add("time", "Напоминания", Reminders.Help, (n,c) => { var m = new Reminders(dir,n,c); return new Feature { Handle=m.Handle, Tick=m.Tick }; });
        Add("apps", "Приложения и привычки", AppPairs.Help, (n,c) => { var m = apps = new AppPairs(dir,n,c) { CanSuggest = CanSuggest, Launched = () => Audit("apps","автозапуск") }; return new Feature { Handle=m.Handle, Tick=m.Tick }; });
        Add("monitor", "Состояние компьютера", HealthWatch.Help, (n,c) => { var m = new HealthWatch(dir,n,c); return new Feature { Handle=m.Handle, Tick=m.Tick }; });
        Add("notes", "Память и история", PetMemory.Help, (n,c) => { var m = new PetMemory(dir,n,c); return new Feature { Handle=m.Handle, Tick=m.Tick }; });
        Add("files", "Файлы", SafeFiles.Help, (n,c) => { var m = new SafeFiles(dir,n,c); return new Feature { Handle=m.Handle, Tick=m.Tick }; });
        Add("web", "Интернет через MCP", NeoReader.Help, (n,c) => { var m = new NeoReader(dir,n,c); return new Feature { Handle=m.Handle, Tick=m.Tick }; });
        Add("system", "Windows", DesktopActions.Help, (n,c) => {
            if (desktop == null) desktop = new DesktopActions(dir,c);
            return new Feature { Handle=desktop.Handle, Tick=(now,running)=>{} };
        });
        timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (s,e) => Pulse();
    }
    void Add(string id, string title, string help, Func<Action<string>,Func<string,bool>,Feature> make)
    {
        Feature instance = null;
        Func<Feature> load = () => instance ?? (instance = make(
            msg => dispatcher.BeginInvoke(new Action(() => Receive(id,msg))),
            prompt => dispatcher.Invoke(() => Confirm(id,prompt))));
        Features.Add(new Feature { Id=id, Title=title, Help=help,
            Handle = input => load().Handle(input), Tick = (now, running) => load().Tick(now,running) });
    }
    bool Confirm(string id, string prompt)
    {
        if (!Enabled(id) || Paused || string.IsNullOrWhiteSpace(prompt)) return false;
        bool ok = ask(prompt) && Enabled(id) && !Paused;
        Audit(id, ok ? "подтверждено" : "отказ"); return ok;
    }
    internal void Set(string id, bool on)
    {
        if (id != "pause" && id != "discover" && !Features.Any(f => f.Id == id)) throw new ArgumentException(nameof(id));
        var updated = new HashSet<string>(enabled);
        if (on) updated.Add(id); else updated.Remove(id);
        Directory.CreateDirectory(dir);
        var temp = policy + ".new"; File.WriteAllLines(temp, updated);
        if (File.Exists(policy)) File.Replace(temp,policy,null); else File.Move(temp,policy);
        enabled.Clear(); enabled.UnionWith(updated); paused = enabled.Contains("pause");
        if (id == "web" && !on) lastWeb = null;
        if (id == "discover" || id == "apps" || id == "pause") discovery?.Reset();
        messages.Clear(); Audit(id,on ? "включено" : "выключено"); Changed?.Invoke();
    }
    void Audit(string id,string verb)
    {
        try {
            if (File.Exists(journal) && new FileInfo(journal).Length > 512000)
                File.WriteAllLines(journal, File.ReadLines(journal).Reverse().Take(500).Reverse().ToArray());
            File.AppendAllText(journal, DateTime.Now.ToString("s") + "  " + id + "  " + verb + Environment.NewLine,Encoding.UTF8);
        } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    string lastWeb;
    internal bool Advisory(string input, out string mode, out string body)
    {
        mode = null; body = null;
        const string draft = "подбери команду ";
        if (input.StartsWith(draft,StringComparison.OrdinalIgnoreCase)) {
            mode = "draft";
            var catalog = string.Join("\n", Features.Where(f => Enabled(f.Id)).Select(f => f.Help));
            if (!Paused && catalog.Length != 0) body = "Catalog:\n" + catalog + "\nRequest:\n" + input.Substring(draft.Length);
        } else if (input.Equals("перескажи страницу",StringComparison.OrdinalIgnoreCase)) {
            mode = "digest";
            if (!Paused && Enabled("web")) body = lastWeb;
        }
        return mode != null;
    }
    internal string Handle(string input, string only = null)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        input = input.Trim();
        if (input == "/help" || input == "возможности") return string.Join("\n\n",Features.Select(f=>f.Title+"\n"+f.Help));
        if (only == null) {
            string id = null;
            switch (input.Split(' ')[0].TrimEnd(':').ToLowerInvariant()) {
                case "веб": case "нео": id="web"; break;
                case "напомни": case "напоминания": id="time"; break;
                case "приложения": id="apps"; break;
                case "монитор": case "здоровье": id="monitor"; break;
                case "запомни": case "предпочтение": id="notes"; break;
                case "файлы": id="files"; break;
                case "система": id="system"; break;
            }
            if (id != null && (!Enabled(id) || Paused || busy))
                return "Команда не выполнена. Открой «Локальный помощник» в трее, проверь паузу и разрешение «" +
                    Features.First(f=>f.Id == id).Title + "».";
        }
        if (busy || Paused) return only == null ? null : "Локальные команды на паузе или выполняется другая операция.";
        busy = true;
        try {
            foreach (var f in Features.Where(x=>only == null || x.Id == only)) {
                if (!Enabled(f.Id)) continue;
                if (f.Id == "time" && only == null && input.StartsWith("забудь ", StringComparison.OrdinalIgnoreCase)
                    && !System.Text.RegularExpressions.Regex.IsMatch(input, @"^забудь\s+(напоминание\s+)?#?\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
                var result = f.Handle(input);
                if (result != null) { Audit(f.Id,"команда обработана"); return result; }
            }
            return only == null ? null : "Включи возможность и проверь формат команды по примерам выше.";
        } catch (Exception ex) { Audit("command",ex.GetType().Name); return "Не удалось выполнить команду: " + ex.GetType().Name; }
        finally { busy = false; }
    }
    internal void Start() => timer.Start();
    internal void Stop() => timer.Stop();
    void Receive(string id, string text)
    {
        if (!Enabled(id) || Paused || string.IsNullOrWhiteSpace(text)) return;
        text = text.Substring(0,Math.Min(text.Length,12000));
        if (id == "web") lastWeb = text;
        Inbox = DateTime.Now.ToString("HH:mm") + "  " + Features.First(f=>f.Id==id).Title + "\n" + text + "\n\n" + Inbox;
        if (Inbox.Length > 40000) Inbox = Inbox.Substring(0,40000);
        if (messages.Count < 12) messages.Enqueue(text.Length > 160 ? text.Substring(0,150)+"…" : text);
        Audit(id,"уведомление"); Changed?.Invoke();
    }
    void Pulse()
    {
        if (busy || Paused || enabled.Count == 0) return;
        busy = true;
        try {
            var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ids = Enabled("apps") && Enabled("discover") && SuggestionsAllowed() ? AppDiscovery.VisibleProcesses() : null;
            if (Enabled("time") || Enabled("apps") || Enabled("monitor") || Enabled("web")) {
                var exclude = new HashSet<string>(File.Exists(Exclusions) ? File.ReadAllLines(Exclusions) : Array.Empty<string>(),StringComparer.OrdinalIgnoreCase);
                foreach (var p in Process.GetProcesses()) using(p) {
                    try {
                        string name = p.ProcessName;
                        if (exclude.Contains(name) || exclude.Contains(name+".exe")) continue;
                        running.Add(name);
                        if (ids != null && ids.Contains((uint)p.Id)) visible.Add(name.ToLowerInvariant());
                    }
                    catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
                }
            }
            var now = DateTime.Now;
            if (ids != null && apps != null) {
                if (discovery == null) discovery = new AppDiscovery(dir, msg => Receive("apps",msg), CanSuggest);
                if (visible.Any(apps.OwnStart)) discovery.Reset();
                else discovery.Observe(now,visible,apps.Trusted);
            }
            foreach (var f in Features) if (Enabled(f.Id)) {
                try { f.Tick(now,running); } catch (Exception e) { Audit(f.Id,e.GetType().Name); }
            }
            if (messages.Count > 0 && now >= nextSpeech && !quiet()) { say(messages.Dequeue()); nextSpeech = now.AddSeconds(20); }
        } catch (Exception e) { Audit("timer",e.GetType().Name); }
        finally { busy = false; }
    }
}
