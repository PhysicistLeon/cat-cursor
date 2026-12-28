using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

/// Behaviour rules produced by the assistant: which sounds, advice or effects are currently muted.
static class PolicyState
{
    static readonly object gate = new object();
    static HashSet<string> muted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    static bool advice, effects;
    public static void Set(IEnumerable<string> sounds, bool muteAdvice, bool hideEffects)
    {
        lock (gate)
        {
            muted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (sounds != null) foreach (string s in sounds) if (!string.IsNullOrWhiteSpace(s)) muted.Add(s.Trim());
            advice = muteAdvice; effects = hideEffects;
        }
    }
    public static void Clear() { lock (gate) { muted.Clear(); advice = false; effects = false; } }
    public static bool Mutes(string family) { lock (gate) return muted.Contains("all") || muted.Contains(family); }
    public static bool MuteAdvice { get { lock (gate) return advice; } }
    public static bool HideEffects { get { lock (gate) return effects; } }
}

/// Runs the optional assistant plugin next to the cat and passes its advice into the speech bubble.
sealed class AssistantHost : IDisposable
{
    readonly Model model; readonly Overlay overlay; readonly string dir, configPath, wikiDir, pluginPath;
    readonly object gate = new object(); Timer timer; Process proc; string lastConfig = ""; bool wasVisible;
    readonly JavaScriptSerializer json = new JavaScriptSerializer();
    readonly Queue<string> pending = new Queue<string>();
    public Action<bool> VisibleChanged; public Action<string, string> Answer; public Action<int, int, int, int> AdviceArea;
    public Action<Dictionary<string, object>, Dictionary<string, object>> ApplyPatch;
    public Action<bool> OnlineChanged;
    volatile bool online; int probing; DateTime nextProbe;
    public bool Online => online;
    void SetOnline(bool value)
    {
        if (online == value) return;
        online = value;
        try { OnlineChanged?.Invoke(value); } catch { }
    }
    void ProbeSoon(string url, string key)
    {
        if (DateTime.UtcNow < nextProbe || Interlocked.CompareExchange(ref probing, 1, 0) != 0) return;
        nextProbe = DateTime.UtcNow.AddSeconds(5);
        System.Threading.Tasks.Task.Run(() =>
        {
            bool ok = false;
            try { ok = Probe(url, key); } catch { }
            finally { Interlocked.Exchange(ref probing, 0); }
            SetOnline(ok && model.set.assistant && model.set.enabled);
        });
    }
    static bool Probe(string url, string key)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        try
        {
            if (!LocalEndpoint.Allowed(url)) return false;
            var endpointUri = new UriBuilder(url.TrimEnd('/') + "/models");
            if (endpointUri.Host == "localhost") endpointUri.Host = "127.0.0.1";
            var req = System.Net.WebRequest.CreateHttp(endpointUri.Uri);
            req.AllowAutoRedirect = false; req.Proxy = null; req.Timeout = req.ReadWriteTimeout = 800; req.Method = "GET";
            if (!string.IsNullOrEmpty(key)) req.Headers["Authorization"] = "Bearer " + key;
            using (var resp = (System.Net.HttpWebResponse)req.GetResponse()) return (int)resp.StatusCode < 400;
        }
        catch (System.Net.WebException e) { e.Response?.Dispose(); return false; }
    }

    public AssistantHost(Model m, Overlay o)
    {
        model = m; overlay = o; dir = Path.Combine(Store.Folder, "assistant"); configPath = Path.Combine(dir, "config.json"); wikiDir = Path.Combine(dir, "wiki");
        pluginPath = Path.Combine(Path.GetDirectoryName(Program.Exe), "plugins", "CatCursor.Assistant.exe");
    }

    public void Start() { try { Directory.CreateDirectory(dir); Directory.CreateDirectory(wikiDir); } catch { } timer = new Timer(_ => Tick(), null, 0, 1000); }

    DateTime startedAt = DateTime.UtcNow;
    DateTime nextRetry = DateTime.MinValue;
    volatile bool promptOpen, installingOffer, failedShown;
    Process server;
    AiChoice running;
    string endpoint, token;
    DateTime deadline, nextCheck;
    bool ready, disposed;
    void StopServer()
    {
        if (server != null)
        {
            try { if (!server.HasExited) server.Kill(); } catch (Exception e) { Log(e.Message); }
            server.Dispose(); server = null;
        }
        ready = false; running = null; SetOnline(false);
    }

    bool PrepareServer(AiChoice selected)
    {
        if (running != selected)
        {
            StopProcess(); StopServer();
            if (selected == null) return true;
            running = selected;
            server = LocalAi.Launch(selected, out endpoint, out token);
            deadline = DateTime.UtcNow.AddMinutes(2);
        }
        if (selected == null) return true;
        if (server == null || server.HasExited) throw new InvalidOperationException("llama-server");
        if (!ready)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("llama-server");
            var req = System.Net.WebRequest.CreateHttp(endpoint + "/models");
            req.AllowAutoRedirect = false; req.Proxy = null; req.Timeout = req.ReadWriteTimeout = 500;
            req.Headers["Authorization"] = "Bearer " + token;
            try { using (req.GetResponse()) ready = true; }
            catch (System.Net.WebException e) { e.Response?.Dispose(); return false; }
        }
        if (DateTime.UtcNow >= nextCheck)
        {
            nextCheck = DateTime.UtcNow.AddDays(7);
            System.Threading.Tasks.Task.Run(() => {
                var better = LocalAi.Recommend(true);
                if (better != null && better.rank > selected.rank && model.set.useAutomatic &&
                    model.set.assistant && model.set.automaticModel == selected && !PolicyState.MuteAdvice && !PolicyState.HideEffects)
                    overlay.SayExternal(Lang.L("assistant.upgrade"), 10);
            });
        }
        return true;
    }

    void Tick()
    {
        lock (gate)
        {
            try
            {
                if (disposed) return;
                bool want = model.set.enabled && model.set.assistant;
                if (want && (!model.set.useAutomatic || model.set.automaticModel == null) && !LocalEndpoint.Allowed(model.set.assistantUrl))
                {
                    StopProcess(); StopServer(); UpdateVisible();
                    if (!failedShown) { failedShown = true; overlay.SayExternal("Укажи локальный адрес модели: 127.0.0.1, [::1] или частный IP локальной сети.", 12); }
                    return;
                }
                if (!want) { StopProcess(); StopServer(); UpdateVisible(); TryOfferInstall(); return; }
                if (!File.Exists(pluginPath)) { StopProcess(); StopServer(); UpdateVisible(); return; }
                try
                {
                    if (DateTime.UtcNow < nextRetry) { UpdateVisible(); return; }
                    if (model.set.useAutomatic && model.set.automaticModel == null) { model.set.useAutomatic = false; model.SaveSoon(); }
                    if (!PrepareServer(model.set.useAutomatic ? model.set.automaticModel : null)) { UpdateVisible(); return; }
                    failedShown = false;
                }
                catch (Exception e)
                {
                    StopProcess(); StopServer(); UpdateVisible(); Log(e.ToString());
                    var s = model.set;
                    if (s.previousModel != null) { s.automaticModel = s.previousModel; s.previousModel = null; model.SaveSoon(); }
                    if (!failedShown) { failedShown = true; overlay.SayExternal(Lang.L("assistant.failed"), 10); }
                    nextRetry = DateTime.UtcNow.AddSeconds(30);
                    return;
                }
                WriteConfig();
                if (proc == null || proc.HasExited) StartProcess();
                ProbeSoon(ready ? endpoint : model.set.assistantUrl, ready ? token : model.set.assistantKey);
                UpdateVisible();
            }
            catch (Exception e) { Log(e.GetType().Name + ": " + e.Message); }
        }
    }

    void WriteConfig()
    {
        string modelKey = ready
            ? (model.set.automaticModel != null ? model.set.automaticModel.name + "@" + model.set.automaticModel.sha.Substring(0, 12) : "local")
            : model.set.assistantModel;
        string profileHint = ready && model.set.automaticModel != null ? (model.set.automaticModel.profileHint ?? "") : "";
        var cfg = new Dictionary<string, object> {
            { "url", ready ? endpoint : model.set.assistantUrl }, { "model", ready ? "cat" : model.set.assistantModel }, { "apiKey", ready ? token : model.set.assistantKey }, { "local", ready },
            { "modelKey", modelKey }, { "profileHint", profileHint },
            { "wiki", wikiDir }, { "everyMinutes", model.set.assistantEvery }, { "screenshots", model.set.assistantScreen },
            { "parent", Process.GetCurrentProcess().Id }
        };
        string text = json.Serialize(cfg);
        if (text == lastConfig && File.Exists(configPath)) return;
        try
        {
            Directory.CreateDirectory(dir); string tmp = configPath + ".new";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (File.Exists(configPath)) File.Replace(tmp, configPath, null); else File.Move(tmp, configPath);
            lastConfig = text;
        }
        catch { StopProcess(); throw; }
    }

    void StartProcess()
    {
        var psi = new ProcessStartInfo(pluginPath, "--config \"" + configPath + "\" --parent " + Process.GetCurrentProcess().Id)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true, StandardOutputEncoding = Encoding.UTF8
        };
        PolicyState.Clear();
        proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) HandleLine(e.Data); };
        proc.Start(); proc.BeginOutputReadLine();
    }

    void HandleLine(string line)
    {
        try
        {
            var d = json.Deserialize<Dictionary<string, object>>(line);
            if (d == null) return;
            string type = d.ContainsKey("type") ? d["type"] as string : null;
            if (type == "hookState")
            {
                var sounds = new List<string>();
                if (d.ContainsKey("muteSounds") && d["muteSounds"] is System.Collections.IEnumerable list) foreach (var x in list) sounds.Add(Convert.ToString(x));
                bool advice = false, effects = false;
                if (d.ContainsKey("muteAdvice")) { try { advice = Convert.ToBoolean(d["muteAdvice"]); } catch { } }
                if (d.ContainsKey("hideEffects")) { try { effects = Convert.ToBoolean(d["hideEffects"]); } catch { } }
                PolicyState.Set(sounds, advice, effects); return;
            }
            if ((type == "proposal" || type == "action") && (LocalCommands?.Paused == true || !model.set.proactive)) return;
            if (type == "proposal") { HandleProposal(d); return; }
            if (type == "action") { ExecutePluginAction(d); return; }
            if (!(d.ContainsKey("text") && d["text"] is string text) || string.IsNullOrWhiteSpace(text)) return;
            if (type == "answer")
            {
                string kind = "dialog"; lock (pending) { if (pending.Count > 0) kind = pending.Dequeue(); }
                var settings = d.ContainsKey("settings") ? d["settings"] as Dictionary<string, object> : null;
                var style = d.ContainsKey("style") ? d["style"] as Dictionary<string, object> : null;
                if ((settings != null && settings.Count > 0) || (style != null && style.Count > 0))
                    ApplyPatch?.Invoke(settings ?? new Dictionary<string, object>(), style ?? new Dictionary<string, object>());
                Answer?.Invoke(text, kind); return;
            }
            if (type != "say") return;
            if (PolicyState.MuteAdvice || PolicyState.HideEffects) return;
            if (d.ContainsKey("target") && d["target"] is System.Collections.IEnumerable targetList && !(d["target"] is string))
            {
                int[] r = new int[4]; int k = 0; foreach (var x in targetList) if (k < 4) r[k++] = Convert.ToInt32(x);
                if (k == 4) AdviceArea?.Invoke(r[0], r[1], r[2], r[3]);
            }
            double seconds = 10;
            if (d.ContainsKey("seconds")) { try { seconds = Convert.ToDouble(d["seconds"]); } catch { } }
            Action<string> rated = null;
            if (TryGetAdviceRating(d, out string adviceId))
                rated = vote => SendCommand(AdviceFeedbackCommand(adviceId, vote));
            overlay.SayExternal(text, (float)seconds, rated);
        }
        catch { }
    }

    internal static bool TryGetAdviceRating(Dictionary<string, object> d, out string adviceId)
    {
        adviceId = null;
        if (d == null) return false;
        string type = d.ContainsKey("type") ? d["type"] as string : null;
        if (type != "say") return false;
        string text = d.ContainsKey("text") ? d["text"] as string : null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        bool rateable = false;
        if (d.ContainsKey("rateable")) { try { rateable = Convert.ToBoolean(d["rateable"]); } catch { } }
        if (!rateable) return false;
        string id = d.ContainsKey("id") ? Convert.ToString(d["id"]) : "";
        if (string.IsNullOrWhiteSpace(id)) return false;
        adviceId = id.Trim();
        return true;
    }

    internal static Dictionary<string, object> AdviceFeedbackCommand(string adviceId, string vote)
    {
        return new Dictionary<string, object> { { "type", "adviceFeedback" }, { "id", adviceId ?? "" }, { "vote", vote ?? "" } };
    }

    void ShowPrompt(string text, Action<bool> answered)
    {
        if (promptOpen) { answered(false); return; }
        promptOpen = true;
        var app = System.Windows.Application.Current;
        if (app == null) { promptOpen = false; answered(false); return; }
        AssistantPrompt.Show(text, yes => { promptOpen = false; try { answered(yes); } catch (Exception e) { Log(e.ToString()); } });
    }

    void HandleProposal(Dictionary<string, object> d)
    {
        if (!model.set.proactive) return;
        string id = d.ContainsKey("id") ? Convert.ToString(d["id"]) : "";
        string text = d.ContainsKey("text") ? Convert.ToString(d["text"]) : "";
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(text)) return;
        if (PolicyState.MuteAdvice || PolicyState.HideEffects || promptOpen) return;
        if ((model.set.quietFullscreen && Fullscreen.Active()) || (model.set.quietSystem && SystemState.SystemQuietActive())) return;
        if (d.TryGetValue("action", out var raw))
        {
            if (!(raw is Dictionary<string,object> proposal) || !AssistantActions.Validate(proposal,out _)) return;
            text += "\n" + json.Serialize(proposal);
        }
        ShowPrompt(text, yes => {
            bool ok = true; string error = "";
            if (!model.set.proactive || LocalCommands?.Paused == true) yes = false;
            if (yes && d.ContainsKey("action") && d["action"] is Dictionary<string, object> action) ok = AssistantActions.TryExecute(action, out error);
            if (!ok) Log("proactive action failed: " + error);
            SendCommand(new Dictionary<string, object> { { "type", "choice" }, { "id", id }, { "choice", yes ? "yes" : "no" }, { "ok", ok } });
        });
    }

    void ExecutePluginAction(Dictionary<string, object> d)
    {
        var action = new Dictionary<string, object> {
            { "tool", d.ContainsKey("tool") ? d["tool"] : "" },
            { "args", d.ContainsKey("args") ? d["args"] : new Dictionary<string, object>() }
        };
        if (d.TryGetValue("id",out object id) && id is string step) LocalCommands?.ApplyAutomatic(step,action);
    }

    void SendCommand(Dictionary<string, object> command)
    {
        lock (gate)
        {
            if (proc == null || proc.HasExited) return;
            try { proc.StandardInput.WriteLine(json.Serialize(command)); proc.StandardInput.Flush(); } catch { }
        }
    }

    void TryOfferInstall()
    {
        if (model.set.assistant || !model.set.enabled || !File.Exists(pluginPath) || promptOpen || installingOffer) return;
        if (model.set.useAutomatic || model.set.automaticModel != null) return;    // a local model is already configured
        if (!string.IsNullOrEmpty(model.set.assistantUrl) && model.set.assistantUrl != "http://127.0.0.1:8080/v1") return;   // a custom server is configured
        string offer = model.set.assistantOffer ?? "";
        if (offer == "declined" || offer == "accepted" || offer == "asked") return;
        if (DateTime.UtcNow - startedAt < TimeSpan.FromSeconds(12)) return;
        if ((model.set.quietFullscreen && Fullscreen.Active()) || (model.set.quietSystem && SystemState.SystemQuietActive())) return;
        model.set.assistantOffer = "asked"; model.SaveSoon();
        ShowPrompt(Lang.L("assistant.offer"), yes => {
            if (!yes) { model.set.assistantOffer = "declined"; model.SaveSoon(); return; }
            model.set.assistantOffer = "accepted"; model.SaveSoon(); StartOfferInstall();
        });
    }

    void StartOfferInstall()
    {
        AiChoice choice = LocalAi.Recommend(false);
        if (choice == null) { overlay.SayExternal(Lang.L("assistant.unsupported"), 10); return; }
        installingOffer = true; overlay.SayExternal(Lang.L("assistant.installing"), 10);
        new Thread(() => {
            try
            {
                using (var cancel = new CancellationTokenSource()) LocalAi.Install(choice, cancel.Token);
                var app = System.Windows.Application.Current;
                if (app != null) app.Dispatcher.BeginInvoke(new Action(() => {
                    lock (gate)
                    {
                        model.set.previousModel = model.set.automaticModel; model.set.automaticModel = choice;
                        model.set.useAutomatic = model.set.assistant = true; installingOffer = false; model.Save();
                    }
                    overlay.SayExternal(Lang.L("assistant.installed"), 10);
                }));
            }
            catch (Exception e)
            {
                Log("offer install failed: " + e); installingOffer = false; overlay.SayExternal(Lang.L("assistant.installFailed"), 10);
            }
        }) { IsBackground = true }.Start();
    }

    public Companion LocalCommands;
    public void SendAsk(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (LocalCommands != null && LocalCommands.Advisory(text, out string mode, out string body))
        {
            if (body == null) { Answer?.Invoke("Нет доступных данных. Проверь разрешения локального помощника.", "chat"); return; }
            Send("chat", new Dictionary<string, object> { { "type", "ask" }, { "mode", mode }, { "textB64", Convert.ToBase64String(Encoding.UTF8.GetBytes(body)) } });
            return;
        }
        var local = LocalCommands?.Handle(text);
        if (local != null) { Answer?.Invoke(local, "chat"); return; }
        var state = new Dictionary<string, object>
        {
            { "settings", new Dictionary<string, object>
                {
                    { "size", model.set.size }, { "opacity", model.set.opacity }, { "messageSize", model.set.messageSize }, { "soundVolume", model.set.soundVolume },
                    { "sounds", model.set.sounds }, { "toy", model.set.toy }, { "quietFullscreen", model.set.quietFullscreen }, { "quietSystem", model.set.quietSystem },
                    { "pauseBattery", model.set.pauseBattery }, { "pauseIdle", model.set.pauseIdle }, { "pauseAfter", model.set.pauseAfter }, { "breakReminder", model.set.breakReminder },
                    { "breakAfter", model.set.breakAfter }, { "breakReset", model.set.breakReset }, { "naps", model.set.naps }, { "hideTyping", model.set.hideTyping }
                }
            },
            { "style", model.Current.ToJson() }
        };
        Send("chat", new Dictionary<string, object> { { "type", "ask" }, { "textB64", Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) }, { "state", state } });
    }
    public void SendSummary() => Send("dialog", new Dictionary<string, object> { { "type", "ask" }, { "mode", "summary" } });
    public void SendHistory() => Send("dialog", new Dictionary<string, object> { { "type", "history" } });
    public void ResetChat()
    {
        lock (gate)
        {
            if (proc == null || proc.HasExited) return;
            try { proc.StandardInput.WriteLine(json.Serialize(new Dictionary<string, object> { { "type", "chatReset" } })); proc.StandardInput.Flush(); } catch { }
        }
    }
    void Send(string kind, Dictionary<string, object> command)
    {
        lock (gate)
        {
            if (proc == null || proc.HasExited) { Answer?.Invoke("Локальная модель не подключена.",kind); return; }
            lock (pending) pending.Enqueue(kind);
            try { proc.StandardInput.WriteLine(json.Serialize(command)); proc.StandardInput.Flush(); }
            catch { lock (pending) pending.Clear(); }
        }
    }
    void UpdateVisible()
    {
        bool visible = proc != null && !proc.HasExited && !(model.set.quietFullscreen && Fullscreen.Active()) && !(model.set.quietSystem && SystemState.SystemQuietActive());
        if (visible == wasVisible) return;
        wasVisible = visible; VisibleChanged?.Invoke(visible);
    }

    void StopProcess()
    {
        var p = proc; proc = null; PolicyState.Clear(); lock (pending) pending.Clear();
        if (p == null) return;
        try { if (!p.HasExited) p.Kill(); p.WaitForExit(1000); } catch { } finally { try { p.Dispose(); } catch { } }
    }

    void Log(string message) { try { File.AppendAllText(Path.Combine(dir, "host.log"), DateTime.Now.ToString("s") + " " + message + "\n", Encoding.UTF8); } catch { } }
    public void Dispose() { lock (gate) { try { timer?.Dispose(); } catch { } timer = null; disposed = true; StopProcess(); StopServer(); if (wasVisible) { wasVisible = false; VisibleChanged?.Invoke(false); } } }
}
