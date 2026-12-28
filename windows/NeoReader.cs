using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Xml;
using System.Xml.Linq;

/// Local BrowserOS neo reader: loopback MCP over Streamable HTTP, fixed Playwright templates
/// and approved RSS/page monitoring. All network work runs in the background.
internal sealed class NeoReader
{
    public const string Help =
        "Веб-помощник BrowserOS neo:\n" +
        "  веб подключи http://127.0.0.1:9210/mcp — разрешить локальный Neo\n" +
        "  веб отключи — запретить сеть\n" +
        "  веб прочитай https://example.com — открыть страницу в своей вкладке\n" +
        "  веб найди погода Москва — поиск в DuckDuckGo\n" +
        "  веб погода https://example.com/rss — разрешить RSS погоды\n" +
        "  веб новости https://example.com/rss — разрешить RSS новостей\n" +
        "  веб погода | веб новости — загрузить сводку по источникам\n" +
        "  веб сводка утро 08:00 | веб сводка вечер 20:00 — расписание\n" +
        "  веб сводка выкл — выключить расписание\n" +
        "  веб следи https://example.com/news — следить за изменениями\n" +
        "  веб следи список | веб следи стоп 1 — список и остановка\n" +
        "  веб помощь — эта справка";

    const int MaxRpcBytes = 1024 * 1024;
    const int MaxRssBytes = 512 * 1024;
    const int MaxPageTextChars = 60000;
    const int MaxNotifyChars = 4000;
    const int MaxWeatherSources = 4;
    const int MaxNewsSources = 8;
    const int MaxMonitors = 16;
    const int MonitorIntervalMinutes = 15;
    const int MaxFeedItems = 5;
    const string SearchBase = "https://html.duckduckgo.com/html/?q=";
    const string ConfigName = "neo-reader.json";

    readonly string dir;
    readonly string configPath;
    readonly Action<string> notify;
    readonly Func<string, bool> confirm;
    readonly INeoTransport transport;
    readonly object gate = new object();
    readonly object monitorBusyGate = new object();
    readonly HashSet<string> monitorBusy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly NeoMcpClient rpc;
    NeoConfig config;

    public NeoReader(string dir, Action<string> notify, Func<string, bool> confirm)
        : this(dir, notify, confirm, null) { }

    internal NeoReader(string dir, Action<string> notify, Func<string, bool> confirm, INeoTransport transport)
    {
        if (string.IsNullOrWhiteSpace(dir)) throw new ArgumentException("dir");
        this.dir = dir;
        configPath = Path.Combine(dir, ConfigName);
        this.notify = notify;
        this.confirm = confirm;
        this.transport = transport ?? new NeoHttpTransport();
        rpc = new NeoMcpClient(this.transport);
        config = LoadConfig();
    }

    public string Handle(string text)
    {
        string line = text == null ? null : text.Trim().TrimStart('\uFEFF');
        if (string.IsNullOrEmpty(line)) return null;
        string body;
        if (!TryStripPrefix(line, out body)) return null;
        body = body.Trim();
        if (body.Length == 0) return Help;
        string cmd, rest;
        SplitFirst(body, out cmd, out rest);
        string keyword = cmd.ToLowerInvariant();
        if (keyword == "помощь" || keyword == "справка" || keyword == "help" || keyword == "?") return Help;
        if (keyword == "подключи" || keyword == "подключить" || keyword == "connect") return SetupEndpoint(rest);
        if (keyword == "отключи" || keyword == "отключить" || keyword == "disconnect") return Disconnect();
        if (keyword == "прочитай" || keyword == "прочитать" || keyword == "read") return ReadCommand(rest);
        if (keyword == "найди" || keyword == "найти" || keyword == "поиск" || keyword == "search") return SearchCommand(rest);
        if (keyword == "погода" || keyword == "weather") return SourceOrFetch(true, rest);
        if (keyword == "новости" || keyword == "новость" || keyword == "news") return SourceOrFetch(false, rest);
        if (keyword == "источники" || keyword == "sources") return ListSources();
        if (keyword == "сводка" || keyword == "summary") return SummaryCommand(rest);
        if (keyword == "следи" || keyword == "следить" || keyword == "monitor") return MonitorCommand(rest);
        return "Неизвестная команда. Напишите: веб помощь";
    }

    public void Tick(DateTime now, HashSet<string> running)
    {
        var actions = new List<Action>();
        lock (gate)
        {
            string ignored;
            if (!NetworkAllowedLocked(out ignored)) return;
            if (!NeoProcessRunning(running)) return;
            bool dirty = false;
            string date = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (config.Morning.Length > 0 && config.LastMorning != date && HasSourcesLocked() &&
                TimeReached(now, config.Morning))
            {
                config.LastMorning = date;
                dirty = true;
                string title = "Утренняя сводка";
                actions.Add(() => QueueSummary(title));
            }
            if (config.Evening.Length > 0 && config.LastEvening != date && HasSourcesLocked() &&
                TimeReached(now, config.Evening))
            {
                config.LastEvening = date;
                dirty = true;
                string title = "Вечерняя сводка";
                actions.Add(() => QueueSummary(title));
            }
            foreach (var monitor in config.Monitors)
            {
                bool busy;
                lock (monitorBusyGate) busy = monitorBusy.Contains(monitor.Url);
                if (busy) continue;
                DateTime last;
                if (TryParseLocal(monitor.LastCheck, out last) && (now - last).TotalMinutes < MonitorIntervalMinutes) continue;
                monitor.LastCheck = FormatLocal(now);
                dirty = true;
                lock (monitorBusyGate) monitorBusy.Add(monitor.Url);
                string url = monitor.Url;
                actions.Add(() => CheckMonitor(url));
            }
            if (dirty) SaveLocked();
        }
        foreach (var action in actions) QueueBackground(action);
    }

    public static void SelfTest()
    {
        NeoReaderTests.Run();
    }

    // ---------- commands ----------

    string SetupEndpoint(string rest)
    {
        string endpoint, error;
        string raw = rest == null ? "" : rest.Trim();
        if (raw.Length == 0) return "Укажите адрес: веб подключи http://127.0.0.1:9210/mcp";
        if (!TryValidateLoopbackEndpoint(raw, out endpoint, out error)) return error;
        if (!Ask("Разрешить подключение к локальному BrowserOS neo " + endpoint + "?")) return "Подключение отменено.";
        lock (gate)
        {
            config.Endpoint = endpoint;
            config.Consent = true;
            SaveLocked();
        }
        rpc.Invalidate();
        QueueBackground(() =>
        {
            try
            {
                rpc.Connect(endpoint);
                SafeNotify("Neo подключён. Инструмент run готов.");
            }
            catch (Exception e)
            {
                SafeNotify("Не удалось подключиться к Neo: " + ErrorText(e));
            }
        });
        return "Подключаю локальный Neo…";
    }

    string Disconnect()
    {
        lock (gate)
        {
            config.Consent = false;
            SaveLocked();
        }
        rpc.Invalidate();
        return "Доступ к сети Neo отключён.";
    }

    string ReadCommand(string rest)
    {
        string url, error;
        string raw = rest == null ? "" : rest.Trim();
        if (raw.Length == 0) return "Укажите ссылку: веб прочитай https://example.com";
        if (!TryNormalizePublicHttps(raw, out url, out error)) return error;
        string endpoint;
        if (!TryGetConfiguredEndpoint(out endpoint)) return SetupHint();
        if (!Ask("Открыть страницу " + CleanLine(url, 240) + " в браузере Neo?")) return "Открытие отменено.";
        QueueBackground(() =>
        {
            try
            {
                var page = ReadPage(endpoint, url);
                SafeNotify("Страница: " + CleanLine(string.IsNullOrEmpty(page.Title) ? page.Url : page.Title, 200) + "\n" +
                    CleanLine(page.Url, 300) + "\n" + CleanBlock(page.Text, MaxNotifyChars));
            }
            catch (Exception e)
            {
                SafeNotify("Не удалось прочитать страницу: " + ErrorText(e));
            }
        });
        return "Читаю страницу…";
    }

    string SearchCommand(string rest)
    {
        string query = CleanQuery(rest);
        if (query.Length == 0) return "Укажите запрос: веб найди погода Москва";
        string endpoint;
        if (!TryGetConfiguredEndpoint(out endpoint)) return SetupHint();
        if (!Ask("Искать «" + query + "» в DuckDuckGo через Neo?")) return "Поиск отменён.";
        string url = SearchBase + Uri.EscapeDataString(query);
        QueueBackground(() =>
        {
            try
            {
                var page = ReadPage(endpoint, url);
                SafeNotify("Поиск: " + query + "\n" + CleanBlock(page.Text, MaxNotifyChars));
            }
            catch (Exception e)
            {
                SafeNotify("Не удалось выполнить поиск: " + ErrorText(e));
            }
        });
        return "Ищу в DuckDuckGo…";
    }

    string SourceOrFetch(bool weather, string rest)
    {
        string raw = rest == null ? "" : rest.Trim();
        if (raw.Length == 0) return FetchSource(weather);
        string url, error;
        if (!TryNormalizePublicHttps(raw, out url, out error)) return error;
        lock (gate)
        {
            var list = weather ? config.Weather : config.News;
            if (list.Contains(url)) return weather ? "Источник погоды уже разрешён." : "Источник новостей уже разрешён.";
            int limit = weather ? MaxWeatherSources : MaxNewsSources;
            if (list.Count >= limit) return "Слишком много источников (максимум " + limit + ").";
        }
        if (!Ask("Разрешить прямое чтение RSS по HTTPS (без браузера): " + (weather ? "источник погоды " : "источник новостей ") + url + "?")) return "Источник не добавлен.";
        lock (gate)
        {
            var list = weather ? config.Weather : config.News;
            if (list.Contains(url)) return weather ? "Источник погоды уже разрешён." : "Источник новостей уже разрешён.";
            int limit = weather ? MaxWeatherSources : MaxNewsSources;
            if (list.Count >= limit) return "Слишком много источников (максимум " + limit + ").";
            list.Add(url);
            SaveLocked();
        }
        return (weather ? "Источник погоды добавлен." : "Источник новостей добавлен.");
    }

    string FetchSource(bool weather)
    {
        List<string> urls;
        lock (gate)
        {
            urls = new List<string>(weather ? config.Weather : config.News);
        }
        if (urls.Count == 0)
            return (weather ? "Источники погоды" : "Источники новостей") +
                " не добавлены. Пример: " + (weather ? "веб погода https://example.com/rss" : "веб новости https://example.com/rss");
        if (!IsConfigured()) return SetupHint();
        QueueBackground(() =>
        {
            try
            {
                string section = BuildDigest(weather ? "Погода" : "Новости", urls);
                SafeNotify(section);
            }
            catch (Exception e)
            {
                SafeNotify("Не удалось загрузить сводку: " + ErrorText(e));
            }
        });
        return weather ? "Загружаю погоду…" : "Загружаю новости…";
    }

    string ListSources()
    {
        lock (gate)
        {
            var sb = new StringBuilder();
            sb.Append("Погода: ").Append(config.Weather.Count).Append(" источник(ов)");
            foreach (var u in config.Weather) sb.Append("\n  ").Append(CleanLine(u, 300));
            sb.Append("\nНовости: ").Append(config.News.Count).Append(" источник(ов)");
            foreach (var u in config.News) sb.Append("\n  ").Append(CleanLine(u, 300));
            return sb.ToString();
        }
    }

    string SummaryCommand(string rest)
    {
        string arg = rest == null ? "" : rest.Trim();
        if (arg.Length == 0) return SummaryStatus();
        if (IsOffWord(arg))
        {
            lock (gate)
            {
                config.Morning = "";
                config.Evening = "";
                SaveLocked();
            }
            return "Расписание сводок выключено.";
        }
        string slot, value;
        SplitFirst(arg, out slot, out value);
        slot = slot.ToLowerInvariant();
        value = (value ?? "").Trim();
        bool morning;
        if (slot == "утро" || slot == "утренняя" || slot == "morning") morning = true;
        else if (slot == "вечер" || slot == "вечерняя" || slot == "evening") morning = false;
        else return "Формат: веб сводка утро 08:00 | веб сводка вечер 20:00 | веб сводка выкл";
        if (value.Length == 0 || IsOffWord(value))
        {
            lock (gate)
            {
                if (morning) config.Morning = "";
                else config.Evening = "";
                SaveLocked();
            }
            return (morning ? "Утренняя сводка" : "Вечерняя сводка") + " выключена.";
        }
        string time;
        if (!TryParseClock(value, out time))
            return "Время нужно в формате ЧЧ:ММ, например 08:00.";
        if (!Ask("Включить " + (morning ? "утреннюю" : "вечернюю") + " сводку в " + time + "?"))
            return "Расписание не изменено.";
        lock (gate)
        {
            if (morning) config.Morning = time;
            else config.Evening = time;
            SaveLocked();
        }
        return (morning ? "Утренняя сводка: " : "Вечерняя сводка: ") + time + ".";
    }

    string SummaryStatus()
    {
        lock (gate)
        {
            var sb = new StringBuilder();
            sb.Append("Расписание: утро ").Append(config.Morning.Length == 0 ? "выкл" : config.Morning)
              .Append(", вечер ").Append(config.Evening.Length == 0 ? "выкл" : config.Evening)
              .Append(". Источников: погода ").Append(config.Weather.Count)
              .Append(", новости ").Append(config.News.Count)
              .Append(". Страниц под наблюдением: ").Append(config.Monitors.Count).Append('.');
            return sb.ToString();
        }
    }

    string MonitorCommand(string rest)
    {
        string arg = rest == null ? "" : rest.Trim();
        if (arg.Length == 0 || arg.Equals("список", StringComparison.OrdinalIgnoreCase) || arg.Equals("list", StringComparison.OrdinalIgnoreCase))
            return MonitorList();
        string action, value;
        SplitFirst(arg, out action, out value);
        action = action.ToLowerInvariant();
        if (action == "стоп" || action == "stop" || action == "удали" || action == "удалить")
        {
            int index;
            if (!int.TryParse((value ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out index) || index < 1)
                return "Укажите номер: веб следи стоп 1";
            string removed = null;
            lock (gate)
            {
                if (index > config.Monitors.Count) return "Нет такого номера. Список: веб следи список";
                removed = config.Monitors[index - 1].Url;
                config.Monitors.RemoveAt(index - 1);
                SaveLocked();
            }
            return "Отслеживание остановлено: " + CleanLine(removed, 300);
        }
        string url, error;
        if (!TryNormalizePublicHttps(arg, out url, out error)) return error;
        if (!IsConfigured()) return SetupHint();
        lock (gate)
        {
            foreach (var m in config.Monitors) if (m.Url == url) return "Уже слежу: " + CleanLine(url, 300);
            if (config.Monitors.Count >= MaxMonitors) return "Слишком много страниц под наблюдением (максимум " + MaxMonitors + ").";
        }
        if (!Ask("Следить за изменениями страницы " + CleanLine(url, 240) + "?")) return "Наблюдение отменено.";
        lock (gate)
        {
            foreach (var m in config.Monitors) if (m.Url == url) return "Уже слежу: " + CleanLine(url, 300);
            if (config.Monitors.Count >= MaxMonitors) return "Слишком много страниц под наблюдением (максимум " + MaxMonitors + ").";
            config.Monitors.Add(new NeoMonitor { Url = url, Label = MakeLabel(url), Hash = "", LastCheck = FormatLocal(DateTime.Now) });
            SaveLocked();
        }
        lock (monitorBusyGate) monitorBusy.Add(url);
        QueueBackground(() => CheckMonitor(url));
        return "Слежу за страницей…";
    }

    string MonitorList()
    {
        lock (gate)
        {
            if (config.Monitors.Count == 0)
                return "Нет отслеживаемых страниц. Пример: веб следи https://example.com/news";
            var sb = new StringBuilder();
            for (int i = 0; i < config.Monitors.Count; i++)
            {
                if (i > 0) sb.Append('\n');
                sb.Append(i + 1).Append(". ").Append(CleanLine(config.Monitors[i].Label, 80))
                  .Append(" — ").Append(CleanLine(config.Monitors[i].Url, 300));
            }
            return sb.ToString();
        }
    }

    // ---------- background jobs ----------

    void QueueSummary(string title)
    {
        List<string> weather, news;
        lock (gate)
        {
            weather = new List<string>(config.Weather);
            news = new List<string>(config.News);
        }
        QueueBackground(() =>
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append(title);
                if (weather.Count > 0) sb.Append("\n\n").Append(BuildDigest("Погода", weather));
                if (news.Count > 0) sb.Append("\n\n").Append(BuildDigest("Новости", news));
                SafeNotify(Cap(sb.ToString().TrimEnd(), MaxNotifyChars));
            }
            catch (Exception e)
            {
                SafeNotify("Не удалось собрать сводку: " + ErrorText(e));
            }
        });
    }

    void CheckMonitor(string url)
    {
        try
        {
            string endpoint;
            if (!TryGetConfiguredEndpoint(out endpoint)) return;
            var page = ReadPage(endpoint, url);
            string normalized = CleanBlock(page.Text, MaxPageTextChars);
            string hash = Sha256Hex(CleanLine(page.Title, 300) + "\n" + normalized);
            string label = null;
            bool baseline = false, changed = false;
            lock (gate)
            {
                NeoMonitor monitor = null;
                foreach (var m in config.Monitors) if (m.Url == url) { monitor = m; break; }
                if (monitor == null) return;
                label = monitor.Label;
                if (string.IsNullOrEmpty(monitor.Hash))
                {
                    monitor.Hash = hash;
                    baseline = true;
                    SaveLocked();
                }
                else if (!string.Equals(monitor.Hash, hash, StringComparison.Ordinal))
                {
                    monitor.Hash = hash;
                    changed = true;
                    SaveLocked();
                }
            }
            if (changed) SafeNotify("Изменение на странице «" + CleanLine(label, 80) + "»: " + CleanLine(url, 300));
            else if (baseline) SafeNotify("Базовый снимок страницы «" + CleanLine(label, 80) + "» сохранён.");
        }
        catch (Exception e)
        {
            string label = url;
            lock (gate)
            {
                foreach (var m in config.Monitors) if (m.Url == url) { label = m.Label; break; }
            }
            SafeNotify("Не удалось проверить «" + CleanLine(label, 80) + "»: " + ErrorText(e));
        }
        finally
        {
            lock (monitorBusyGate) monitorBusy.Remove(url);
        }
    }

    NeoRunResult ReadPage(string endpoint, string url)
    {
        string taskId;
        lock (gate) taskId = config.TaskId;
        string code = BuildReadTemplate(url, taskId);
        NeoRunResult result = rpc.Run(endpoint, code);
        if (IsSafeTaskId(result.TaskId))
        {
            lock (gate)
            {
                if (config.TaskId != result.TaskId)
                {
                    config.TaskId = result.TaskId;
                    SaveLocked();
                }
            }
        }
        else result.TaskId = null;
        if (!string.IsNullOrEmpty(result.Url))
        {
            string normalized, error;
            Uri finalUri;
            string candidate = Uri.TryCreate(result.Url, UriKind.Absolute, out finalUri)
                ? finalUri.GetLeftPart(UriPartial.Query) : result.Url;
            if (!TryNormalizePublicHttps(candidate, out normalized, out error))
                throw new NeoException("Страница ушла на недопустимый адрес.");
            result.Url = normalized;
        }
        if (string.IsNullOrEmpty(result.Text)) throw new NeoException("Страница пуста.");
        return result;
    }

    void QueueBackground(Action action)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { action(); }
            catch (Exception e) { SafeNotify("Ошибка Neo: " + ErrorText(e)); }
        });
    }

    void SafeNotify(string message)
    {
        if (notify == null || string.IsNullOrEmpty(message)) return;
        try { notify(message); } catch { }
    }

    bool Ask(string prompt)
    {
        if (confirm == null) return false;
        try { return confirm(prompt); } catch { return false; }
    }

    // ---------- RSS ----------

    string BuildDigest(string title, List<string> urls)
    {
        var sb = new StringBuilder();
        sb.Append(title).Append(':');
        foreach (var url in urls)
        {
            string label = HostOf(url);
            try
            {
                var lines = FetchFeed(url);
                foreach (var line in lines) sb.Append("\n• ").Append(CleanLine(line, 280));
            }
            catch (Exception e)
            {
                sb.Append("\n• ").Append(CleanLine(label, 80)).Append(": ошибка — ").Append(ErrorText(e));
            }
        }
        return Cap(sb.ToString(), MaxNotifyChars);
    }

    List<string> FetchFeed(string url)
    {
        var request = new NeoHttpRequest
        {
            Method = "GET",
            Url = url,
            TimeoutMs = 8000,
            MaxBytes = MaxRssBytes
        };
        request.Headers["Accept"] = "application/rss+xml, application/atom+xml, application/xml, text/xml;q=0.9";
        NeoHttpResponse response = transport.Send(request);
        if (NeoHttpTransport.IsRedirectStatus(response.Status)) throw new NeoException("перенаправление запрещено");
        if (response.Status < 200 || response.Status >= 300) throw new NeoException("HTTP " + response.Status);
        string ct = (response.ContentType ?? "").Trim().ToLowerInvariant();
        bool xml = ct.StartsWith("application/rss+xml") || ct.StartsWith("application/atom+xml") ||
            ct.StartsWith("application/xml") || ct.StartsWith("text/xml") || ct.StartsWith("application/x-rss+xml");
        if (!xml) throw new NeoException("это не RSS/XML");
        byte[] bytes = response.Body ?? new byte[0];
        if (bytes.Length == 0) throw new NeoException("пустой ответ");
        if (bytes.Length > MaxRssBytes) throw new NeoException("слишком большой источник");
        return ParseFeed(bytes);
    }

    static List<string> ParseFeed(byte[] bytes)
    {
        var items = new List<string>();
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxRssBytes,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = true
            };
            XDocument doc;
            using (var ms = new MemoryStream(bytes, false))
            using (var reader = XmlReader.Create(ms, settings))
                doc = XDocument.Load(reader, LoadOptions.None);
            foreach (var element in doc.Descendants())
            {
                if (!element.Name.LocalName.Equals("item", StringComparison.OrdinalIgnoreCase) &&
                    !element.Name.LocalName.Equals("entry", StringComparison.OrdinalIgnoreCase)) continue;
                string title = ChildText(element, "title");
                string description = ChildText(element, "description");
                if (string.IsNullOrEmpty(description)) description = ChildText(element, "summary");
                if (string.IsNullOrEmpty(description)) description = ChildText(element, "content");
                string link = ChildLink(element);
                string line = CleanLine(title + (title.Length > 0 && description.Length > 0 ? " — " : "") + description, 280);
                if (line.Length == 0) line = CleanLine(link, 280);
                if (line.Length == 0) continue;
                items.Add(line);
                if (items.Count >= MaxFeedItems) break;
            }
        }
        catch (NeoException) { throw; }
        catch (Exception) { throw new NeoException("некорректный RSS/Atom"); }
        if (items.Count == 0) throw new NeoException("в источнике нет записей");
        return items;
    }

    static string ChildText(XElement parent, string localName)
    {
        foreach (var child in parent.Elements())
        {
            if (child.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase))
                return child.Value ?? "";
        }
        return "";
    }

    static string ChildLink(XElement parent)
    {
        foreach (var child in parent.Elements())
        {
            if (!child.Name.LocalName.Equals("link", StringComparison.OrdinalIgnoreCase)) continue;
            var href = child.Attribute("href");
            if (href != null) return href.Value ?? "";
            return child.Value ?? "";
        }
        return "";
    }

    // ---------- fixed Playwright template ----------

    static string BuildReadTemplate(string url, string taskId)
    {
        string taskLiteral = IsSafeTaskId(taskId) ? JsString(taskId) : "\"\"";
        string urlLiteral = JsString(url);
        return
            "const savedTask = " + taskLiteral + ";\n" +
            "let task = null;\n" +
            "if (savedTask) { try { task = await neo.task(savedTask); } catch (e) { task = null; } }\n" +
            "if (!task) task = await neo.createTask(\"Cat Cursor reader\");\n" +
            "{ const page = await task.newPage();\n" +
            "try {\n" +
            "  const response = await page.goto(" + urlLiteral + ", { waitUntil: \"domcontentloaded\", timeout: 20000 });\n" +
            "  const finalUrl = page.url();\n" +
            "  if (!finalUrl.startsWith(\"https://\")) throw new Error(\"only https\");\n" +
            "  const title = await page.title();\n" +
            "  const { markdown } = await neo.readMarkdown({ page, limit: 12000 });\n" +
            "  return JSON.stringify({ ok: true, taskId: task.id, tabId: page.tabId, title: title, url: finalUrl, status: response ? response.status() : 0, text: markdown });\n" +
            "} finally {\n" +
            "  try { await page.close(); } catch (e) {} }\n" +
            "}\n";
    }

    static string JsString(string value)
    {
        string s = new JavaScriptSerializer { MaxJsonLength = 65536 }.Serialize(value ?? "");
        return s.Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029");
    }

    // ---------- config ----------

    NeoConfig LoadConfig()
    {
        var c = new NeoConfig();
        try
        {
            if (!File.Exists(configPath)) return c;
            var info = new FileInfo(configPath);
            if (info.Length <= 0 || info.Length > 512 * 1024) return c;
            string text = File.ReadAllText(configPath, Encoding.UTF8);
            var js = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024, RecursionLimit = 32 };
            var root = js.DeserializeObject(text) as Dictionary<string, object>;
            if (root == null) return c;
            string endpoint = StringValue(root, "endpoint");
            string normalized, error;
            if (endpoint.Length > 0 && TryValidateLoopbackEndpoint(endpoint, out normalized, out error)) c.Endpoint = normalized;
            c.Consent = BoolValue(root, "consent") && c.Endpoint.Length > 0;
            string taskId = StringValue(root, "taskId");
            c.TaskId = IsSafeTaskId(taskId) ? taskId : "";
            ReadUrlList(root, "weather", MaxWeatherSources, c.Weather);
            ReadUrlList(root, "news", MaxNewsSources, c.News);
            c.Morning = ReadClock(root, "morning");
            c.Evening = ReadClock(root, "evening");
            c.LastMorning = ReadDate(root, "lastMorning");
            c.LastEvening = ReadDate(root, "lastEvening");
            var monitors = Value(root, "monitors") as object[];
            if (monitors != null)
            {
                foreach (var item in monitors)
                {
                    if (c.Monitors.Count >= MaxMonitors) break;
                    var d = item as Dictionary<string, object>;
                    if (d == null) continue;
                    string rawUrl = StringValue(d, "url");
                    string url;
                    if (!TryNormalizePublicHttps(rawUrl, out url, out error)) continue;
                    if (ContainsUrl(c.Monitors, url)) continue;
                    var m = new NeoMonitor { Url = url };
                    m.Label = CleanLine(StringValue(d, "label"), 80);
                    if (m.Label.Length == 0) m.Label = MakeLabel(url);
                    string hash = StringValue(d, "hash");
                    m.Hash = IsHexHash(hash) ? hash : "";
                    string last = StringValue(d, "lastCheck");
                    DateTime parsed;
                    m.LastCheck = TryParseLocal(last, out parsed) ? last : "";
                    c.Monitors.Add(m);
                }
            }
        }
        catch { return new NeoConfig(); }
        return c;
    }

    static bool ContainsUrl(List<NeoMonitor> list, string url)
    {
        foreach (var m in list) if (m.Url == url) return true;
        return false;
    }

    static void ReadUrlList(Dictionary<string, object> root, string key, int limit, List<string> target)
    {
        var arr = Value(root, key) as object[];
        if (arr == null) return;
        foreach (var item in arr)
        {
            if (target.Count >= limit) break;
            string url, error;
            if (!TryNormalizePublicHttps(item as string, out url, out error)) continue;
            if (!target.Contains(url)) target.Add(url);
        }
    }

    static string ReadClock(Dictionary<string, object> root, string key)
    {
        string clock;
        return TryParseClock(StringValue(root, key), out clock) ? clock : "";
    }

    static string ReadDate(Dictionary<string, object> root, string key)
    {
        string s = StringValue(root, key);
        DateTime d;
        return DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d) ? s : "";
    }

    void SaveLocked()
    {
        try
        {
            var d = new Dictionary<string, object>
            {
                { "endpoint", config.Endpoint ?? "" },
                { "consent", config.Consent },
                { "taskId", config.TaskId ?? "" },
                { "weather", config.Weather.ToArray() },
                { "news", config.News.ToArray() },
                { "morning", config.Morning ?? "" },
                { "evening", config.Evening ?? "" },
                { "lastMorning", config.LastMorning ?? "" },
                { "lastEvening", config.LastEvening ?? "" },
                { "monitors", MonitorJson() }
            };
            string json = new JavaScriptSerializer { MaxJsonLength = 256 * 1024 }.Serialize(d);
            File.WriteAllText(configPath, json, new UTF8Encoding(false));
        }
        catch { }
    }

    object[] MonitorJson()
    {
        var list = new List<object>();
        foreach (var m in config.Monitors)
        {
            list.Add(new Dictionary<string, object>
            {
                { "url", m.Url ?? "" },
                { "label", m.Label ?? "" },
                { "hash", m.Hash ?? "" },
                { "lastCheck", m.LastCheck ?? "" }
            });
        }
        return list.ToArray();
    }

    bool IsConfigured()
    {
        lock (gate) return config.Consent && config.Endpoint.Length > 0;
    }

    bool TryGetConfiguredEndpoint(out string endpoint)
    {
        lock (gate)
        {
            string configured;
            if (NetworkAllowedLocked(out configured))
            {
                endpoint = configured;
                return true;
            }
            endpoint = null;
            return false;
        }
    }

    bool NetworkAllowedLocked(out string endpoint)
    {
        endpoint = config.Consent ? config.Endpoint : null;
        return !string.IsNullOrEmpty(endpoint);
    }

    bool HasSourcesLocked()
    {
        return config.Weather.Count > 0 || config.News.Count > 0;
    }

    string SetupHint()
    {
        return "Не подключён BrowserOS neo. Хотите установить его для чтения сайтов? Включите локальный MCP-сервер и укажите его адрес, например: веб подключи http://127.0.0.1:9210/mcp";
    }

    // ---------- validation / text helpers ----------

    static bool TryStripPrefix(string line, out string body)
    {
        body = null;
        string[] prefixes = { "веб", "нео" };
        foreach (var prefix in prefixes)
        {
            if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (line.Length == prefix.Length)
            {
                body = "";
                return true;
            }
            char c = line[prefix.Length];
            if (c == ' ' || c == '\t' || c == ':' || c == ',')
            {
                body = line.Substring(prefix.Length + 1).TrimStart(' ', '\t', ':', ',');
                return true;
            }
        }
        return false;
    }

    static void SplitFirst(string text, out string first, out string rest)
    {
        text = text == null ? "" : text.Trim();
        int i = 0;
        while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
        first = text.Substring(0, i);
        rest = i >= text.Length ? "" : text.Substring(i).Trim();
    }

    static bool IsOffWord(string text)
    {
        string s = (text ?? "").Trim().ToLowerInvariant();
        return s == "выкл" || s == "стоп" || s == "off" || s == "disable" || s == "нет";
    }

    static bool TryParseClock(string text, out string normalized)
    {
        normalized = null;
        string s = (text ?? "").Trim();
        DateTime t;
        if (!DateTime.TryParseExact(s, new[] { "H:mm", "HH:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) return false;
        normalized = t.ToString("HH:mm", CultureInfo.InvariantCulture);
        return true;
    }

    static bool TimeReached(DateTime now, string clock)
    {
        string normalized;
        if (!TryParseClock(clock, out normalized)) return false;
        string[] parts = normalized.Split(':');
        int hour = int.Parse(parts[0], CultureInfo.InvariantCulture);
        int minute = int.Parse(parts[1], CultureInfo.InvariantCulture);
        return now.TimeOfDay >= new TimeSpan(hour, minute, 0);
    }

    static bool NeoProcessRunning(HashSet<string> running)
    {
        if (running == null || running.Count == 0) return false;
        foreach (var name in running)
        {
            if (string.IsNullOrEmpty(name)) continue;
            string n = name.Trim().ToLowerInvariant();
            if (n.EndsWith(".exe", StringComparison.Ordinal)) n = n.Substring(0, n.Length - 4);
            if (n.Length == 0) continue;
            if (n.IndexOf("browseros", StringComparison.Ordinal) >= 0 ||
                n.IndexOf("browserclaw", StringComparison.Ordinal) >= 0 ||
                n.IndexOf("neo", StringComparison.Ordinal) >= 0 ||
                n == "browser")
                return true;
        }
        return false;
    }

    static string FormatLocal(DateTime now)
    {
        return now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
    }

    static bool TryParseLocal(string text, out DateTime value)
    {
        return DateTime.TryParseExact(text ?? "", "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out value);
    }

    static bool TryValidateLoopbackEndpoint(string text, out string normalized, out string error)
    {
        normalized = null;
        error = null;
        string raw = (text ?? "").Trim();
        if (raw.Length == 0 || raw.Length > 300)
        {
            error = "Некорректный адрес Neo.";
            return false;
        }
        foreach (char c in raw)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                error = "Адрес Neo не должен содержать пробелы или управляющие символы.";
                return false;
            }
        }
        Uri uri;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out uri))
        {
            error = "Некорректный адрес Neo.";
            return false;
        }
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            error = "Адрес Neo должен начинаться с http:// или https://.";
            return false;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
        {
            error = "Адрес Neo не должен содержать логин или якорь.";
            return false;
        }
        if (!IsLoopbackHost(uri))
        {
            error = "Нужен только локальный loopback-адрес Neo (127.0.0.1, localhost или ::1).";
            return false;
        }
        normalized = uri.AbsoluteUri;
        return true;
    }

    static bool IsLoopbackHost(Uri uri)
    {
        string host = (uri.Host ?? "").Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        if (host == "localhost") return true;
        IPAddress ip;
        if (IPAddress.TryParse(host, out ip)) return IPAddress.IsLoopback(ip);
        return false;
    }

    static bool TryNormalizePublicHttps(string text, out string normalized, out string error)
    {
        normalized = null;
        error = null;
        string raw = (text ?? "").Trim();
        if (raw.Length == 0 || raw.Length > 2048)
        {
            error = "Нужна публичная HTTPS-ссылка.";
            return false;
        }
        foreach (char c in raw)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                error = "Ссылка не должна содержать пробелы или управляющие символы.";
                return false;
            }
        }
        Uri uri;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out uri))
        {
            error = "Нужна публичная HTTPS-ссылка.";
            return false;
        }
        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            error = "Разрешены только публичные HTTPS-ссылки.";
            return false;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
        {
            error = "Ссылка не должна содержать логин или якорь.";
            return false;
        }
        string host = (uri.Host ?? "").Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        if (!IsPublicHost(host))
        {
            error = "Ссылка должна вести на публичный сайт, а не в локальную сеть.";
            return false;
        }
        normalized = uri.AbsoluteUri;
        return true;
    }

    static bool IsPublicHost(string host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        if (host == "localhost" || host.EndsWith(".localhost") || host.EndsWith(".local") ||
            host.EndsWith(".internal") || host.EndsWith(".lan") || host.EndsWith(".home.arpa") || host.EndsWith(".corp"))
            return false;
        IPAddress ip;
        if (IPAddress.TryParse(host, out ip)) return IsPublicIp(ip);
        return host.IndexOf('.') > 0 && host.IndexOf('.') < host.Length - 1;
    }

    static bool IsPublicIp(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.Broadcast) || IPAddress.IsLoopback(ip))
            return false;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224) return false;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;
            if (b[0] == 169 && b[1] == 254) return false;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;
            if (b[0] == 192 && b[1] == 168) return false;
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false;
            if (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2)) return false;
            if (b[0] == 198 && b[1] == 51 && b[2] == 100) return false;
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return false;
            return true;
        }
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6Teredo) return false;
            byte[] b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return false; // unique local fc00::/7
            bool mapped = true;
            for (int i = 0; i < 10; i++) if (b[i] != 0) { mapped = false; break; }
            if (mapped && b[10] == 0xFF && b[11] == 0xFF)
            {
                var v4 = new IPAddress(new[] { b[12], b[13], b[14], b[15] });
                return IsPublicIp(v4);
            }
            return true;
        }
        return false;
    }

    static string CleanQuery(string text)
    {
        if (text == null) return "";
        var sb = new StringBuilder();
        bool lastSpace = false;
        foreach (char raw in text)
        {
            char c = char.IsControl(raw) ? ' ' : raw;
            if (IsInvisible(c)) continue;
            if (char.IsWhiteSpace(c))
            {
                if (!lastSpace && sb.Length > 0) sb.Append(' ');
                lastSpace = true;
            }
            else
            {
                sb.Append(c);
                lastSpace = false;
            }
            if (sb.Length >= 200) break;
        }
        return sb.ToString().Trim();
    }

    static string CleanLine(string text, int max)
    {
        return CleanBlock(text, max).Replace('\n', ' ').Trim();
    }

    static string CleanBlock(string text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string s = StripMarkup(text);
        s = s.Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new StringBuilder(s.Length);
        bool previousSpace = false, previousNewline = false;
        foreach (char raw in s)
        {
            char c = raw;
            if (IsInvisible(c)) continue;
            if (c == '\n')
            {
                while (sb.Length > 0 && sb[sb.Length - 1] == ' ') sb.Length--;
                if (sb.Length > 0 && !previousNewline) sb.Append('\n');
                previousNewline = true;
                previousSpace = false;
            }
            else if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                if (!previousSpace && !previousNewline && sb.Length > 0) sb.Append(' ');
                previousSpace = true;
            }
            else
            {
                sb.Append(c);
                previousSpace = false;
                previousNewline = false;
            }
            if (sb.Length >= max + 200) break;
        }
        string result = sb.ToString().Trim();
        return Cap(result, max);
    }

    static string StripMarkup(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string s = RemoveBlocks(text, "script");
        s = RemoveBlocks(s, "style");
        s = RemoveTags(s);
        try { s = WebUtility.HtmlDecode(s); } catch { }
        s = RemoveBlocks(s, "script");
        s = RemoveBlocks(s, "style");
        return RemoveTags(s);
    }

    static string RemoveBlocks(string text, string tag)
    {
        string open = "<" + tag;
        string close = "</" + tag + ">";
        int pos = 0;
        var sb = new StringBuilder();
        while (pos < text.Length)
        {
            int start = text.IndexOf(open, pos, StringComparison.OrdinalIgnoreCase);
            if (start < 0) { sb.Append(text, pos, text.Length - pos); break; }
            sb.Append(text, pos, start - pos);
            int end = text.IndexOf(close, start, StringComparison.OrdinalIgnoreCase);
            if (end < 0) break;
            pos = end + close.Length;
        }
        return sb.ToString();
    }

    static string RemoveTags(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool inTag = false;
        int tagLength = 0;
        foreach (char c in text)
        {
            if (c == '<')
            {
                inTag = true;
                tagLength = 1;
                continue;
            }
            if (inTag)
            {
                tagLength++;
                if (c == '>') { inTag = false; sb.Append(' '); }
                else if (tagLength > 500) { inTag = false; sb.Append(" &lt; "); }
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    static bool IsInvisible(char c)
    {
        return (c >= '\u200B' && c <= '\u200F') || (c >= '\u202A' && c <= '\u202E') ||
            (c >= '\u2060' && c <= '\u206F') || c == '\uFEFF';
    }

    static string Cap(string text, int max)
    {
        if (text == null) return "";
        if (text.Length <= max) return text;
        if (max <= 1) return text.Substring(0, max);
        return text.Substring(0, max - 1).TrimEnd() + "…";
    }

    static string ErrorText(Exception e)
    {
        if (e == null) return "неизвестная ошибка";
        string message = CleanLine(e.Message, 220);
        if (message.Length == 0) return e.GetType().Name;
        return message;
    }

    static string MakeLabel(string url)
    {
        try
        {
            var uri = new Uri(url);
            string path = uri.AbsolutePath;
            if (path == "/") path = "";
            string label = CleanLine(uri.Host + path, 60);
            return label.Length > 0 ? label : CleanLine(url, 60);
        }
        catch { return CleanLine(url, 60); }
    }

    static string HostOf(string url)
    {
        try { return new Uri(url).Host; } catch { return "источник"; }
    }

    static string Sha256Hex(string text)
    {
        using (var sha = SHA256.Create())
        {
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
            var sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }

    static bool IsSafeTaskId(string taskId)
    {
        if (string.IsNullOrEmpty(taskId) || taskId.Length > 128) return false;
        foreach (char c in taskId)
        {
            bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                c == '-' || c == '_' || c == '.' || c == ':';
            if (!ok) return false;
        }
        return true;
    }

    static bool IsHexHash(string hash)
    {
        if (string.IsNullOrEmpty(hash) || hash.Length != 64) return false;
        foreach (char c in hash)
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
        return true;
    }

    static string StringValue(Dictionary<string, object> d, string key)
    {
        object v;
        if (d == null || !d.TryGetValue(key, out v)) return "";
        return v as string ?? "";
    }

    static object Value(Dictionary<string, object> d, string key)
    {
        object v;
        if (d == null || !d.TryGetValue(key, out v)) return null;
        return v;
    }

    static bool BoolValue(Dictionary<string, object> d, string key)
    {
        object v = Value(d, key);
        return v is bool && (bool)v;
    }

    sealed class NeoConfig
    {
        public string Endpoint = "";
        public bool Consent;
        public string TaskId = "";
        public List<string> Weather = new List<string>();
        public List<string> News = new List<string>();
        public string Morning = "";
        public string Evening = "";
        public string LastMorning = "";
        public string LastEvening = "";
        public List<NeoMonitor> Monitors = new List<NeoMonitor>();
    }

    sealed class NeoMonitor
    {
        public string Url = "";
        public string Label = "";
        public string Hash = "";
        public string LastCheck = "";
    }
}

internal sealed class NeoRunResult
{
    public string TaskId = "";
    public string Title = "";
    public string Url = "";
    public string Text = "";
}

internal sealed class NeoException : Exception
{
    public readonly int HttpStatus;
    public readonly int RpcCode;
    public NeoException(string message, int httpStatus = 0, int rpcCode = 0, Exception inner = null)
        : base(message, inner)
    {
        HttpStatus = httpStatus;
        RpcCode = rpcCode;
    }
    public bool SessionExpired
    {
        get
        {
            return HttpStatus == 404 ||
                (Message ?? "").IndexOf("session not found", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}

internal sealed class NeoHttpRequest
{
    public string Method = "POST";
    public string Url = "";
    public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public byte[] Body = new byte[0];
    public int TimeoutMs = 12000;
    public int MaxBytes = 1024 * 1024;
    public int? ResponseId;
}

internal sealed class NeoHttpResponse
{
    public int Status;
    public string ContentType = "";
    public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public byte[] Body = new byte[0];
}

internal interface INeoTransport
{
    NeoHttpResponse Send(NeoHttpRequest request);
}

internal sealed class NeoHttpTransport : INeoTransport
{
    internal static bool IsRedirectStatus(int status)
    {
        return status >= 300 && status < 400;
    }

    internal static HttpWebRequest CreateRequest(NeoHttpRequest request)
    {
        var req = (HttpWebRequest)WebRequest.Create(request.Url);
        req.Method = request.Method;
        req.Proxy = null;
        req.AllowAutoRedirect = false;
        req.Timeout = request.TimeoutMs;
        req.ReadWriteTimeout = request.TimeoutMs;
        req.UserAgent = "CatCursor/1.7";
        req.KeepAlive = false;
        req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        if (request.Headers != null)
        {
            foreach (var pair in request.Headers)
            {
                if (pair.Key.Equals("Accept", StringComparison.OrdinalIgnoreCase)) req.Accept = pair.Value;
                else if (pair.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) req.ContentType = pair.Value;
                else if (pair.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) req.UserAgent = pair.Value;
                else req.Headers[pair.Key] = pair.Value;
            }
        }
        if (request.Method == "POST")
        {
            if (string.IsNullOrEmpty(req.ContentType)) req.ContentType = "application/json";
            if (string.IsNullOrEmpty(req.Accept)) req.Accept = "application/json, text/event-stream";
        }
        return req;
    }

    public NeoHttpResponse Send(NeoHttpRequest request)
    {
        try
        {
            HttpWebRequest req = CreateRequest(request);
            if (request.Method == "POST" && request.Body != null && request.Body.Length > 0)
            {
                using (var stream = req.GetRequestStream())
                    stream.Write(request.Body, 0, request.Body.Length);
            }
            HttpWebResponse response = null;
            try
            {
                response = (HttpWebResponse)req.GetResponse();
            }
            catch (WebException e)
            {
                response = e.Response as HttpWebResponse;
                if (response == null) throw new NeoException(WebError(e.Status));
            }
            using (response)
            {
                int status = (int)response.StatusCode;
                if (IsRedirectStatus(status)) throw new NeoException("перенаправление запрещено", status);
                var result = new NeoHttpResponse
                {
                    Status = status,
                    ContentType = response.ContentType ?? ""
                };
                foreach (string key in response.Headers.AllKeys)
                {
                    if (key != null) result.Headers[key] = response.Headers[key];
                }
                if (status >= 200 && status < 300 && request.ResponseId.HasValue &&
                    result.ContentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase))
                {
                    using (var stream = response.GetResponseStream())
                        result.Body = ReadSseUntil(stream, request.ResponseId.Value, request.MaxBytes, request.TimeoutMs);
                }
                else if (response.GetResponseStream() != null)
                {
                    using (var stream = response.GetResponseStream())
                        result.Body = ReadLimited(stream, request.MaxBytes);
                }
                return result;
            }
        }
        catch (NeoException) { throw; }
        catch (WebException e) { throw new NeoException(WebError(e.Status)); }
        catch (IOException) { throw new NeoException("таймаут или обрыв связи с Neo"); }
        catch (InvalidOperationException) { throw new NeoException("некорректный адрес Neo"); }
        catch (Exception e) { throw new NeoException("ошибка сети: " + CleanOneLine(e.Message)); }
    }

    static string WebError(WebExceptionStatus status)
    {
        if (status == WebExceptionStatus.Timeout) return "таймаут ответа Neo";
        if (status == WebExceptionStatus.NameResolutionFailure) return "адрес не найден";
        if (status == WebExceptionStatus.ConnectFailure) return "нет соединения с Neo";
        if (status == WebExceptionStatus.TrustFailure) return "ошибка TLS";
        return "сетевая ошибка (" + status + ")";
    }

    static string CleanOneLine(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder();
        foreach (char c in s)
        {
            if (char.IsControl(c)) sb.Append(' ');
            else sb.Append(c);
            if (sb.Length >= 160) break;
        }
        return sb.ToString().Trim();
    }

    static byte[] ReadLimited(Stream stream, int max)
    {
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[8192];
            int n;
            while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (ms.Length + n > max) throw new NeoException("слишком большой ответ");
                ms.Write(buffer, 0, n);
            }
            return ms.ToArray();
        }
    }

    static byte[] ReadSseUntil(Stream stream, int expectedId, int max, int timeoutMs)
    {
        var output = new MemoryStream();
        var line = new MemoryStream();
        var data = new StringBuilder();
        var buffer = new byte[4096];
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (watch.ElapsedMilliseconds > timeoutMs + 500) throw new NeoException("таймаут ответа Neo");
            int n;
            try { n = stream.Read(buffer, 0, buffer.Length); }
            catch { throw new NeoException("таймаут ответа Neo"); }
            if (n <= 0) break;
            for (int i = 0; i < n; i++)
            {
                byte b = buffer[i];
                if (output.Length >= max) throw new NeoException("слишком большой поток Neo");
                output.WriteByte(b);
                if (line.Length >= 32768) throw new NeoException("слишком длинная строка Neo");
                line.WriteByte(b);
                if (b != (byte)'\n') continue;
                string text = Encoding.UTF8.GetString(line.ToArray());
                line.SetLength(0);
                if (text.EndsWith("\r\n", StringComparison.Ordinal)) text = text.Substring(0, text.Length - 2);
                else if (text.EndsWith("\n", StringComparison.Ordinal)) text = text.Substring(0, text.Length - 1);
                if (text.Length == 0)
                {
                    if (data.Length == 0) continue;
                    string payload = data.ToString().TrimEnd('\n');
                    data.Length = 0;
                    if (IsResponsePayload(payload, expectedId)) return output.ToArray();
                }
                else if (text.StartsWith("data:", StringComparison.Ordinal))
                {
                    string value = text.Substring(5);
                    if (value.StartsWith(" ", StringComparison.Ordinal)) value = value.Substring(1);
                    data.Append(value).Append('\n');
                    if (data.Length > max) throw new NeoException("слишком большой поток Neo");
                }
            }
        }
        return output.ToArray();
    }

    static bool IsResponsePayload(string payload, int expectedId)
    {
        try
        {
            var js = new JavaScriptSerializer { MaxJsonLength = 64 * 1024, RecursionLimit = 16 };
            var obj = js.DeserializeObject(payload);
            if (MatchesId(obj, expectedId)) return true;
            var arr = obj as object[];
            if (arr != null)
                foreach (var item in arr)
                    if (MatchesId(item, expectedId)) return true;
        }
        catch { }
        return false;
    }

    static bool MatchesId(object obj, int expectedId)
    {
        var d = obj as Dictionary<string, object>;
        if (d == null || !d.ContainsKey("id")) return false;
        try { return Convert.ToInt64(d["id"], CultureInfo.InvariantCulture) == expectedId; }
        catch { return false; }
    }
}

internal sealed class NeoMcpClient
{
    const int ProtocolTimeoutMs = 12000;
    const int RunTimeoutMs = 30000;
    readonly INeoTransport transport;
    readonly object rpcLock = new object();
    int resetVersion;
    int seenVersion;
    string sessionId;
    string protocolVersion;
    string runArgName;
    bool initialized;
    int nextId;

    public NeoMcpClient(INeoTransport transport)
    {
        this.transport = transport;
    }

    public void Invalidate()
    {
        Interlocked.Increment(ref resetVersion);
    }

    public void Connect(string endpoint)
    {
        lock (rpcLock)
        {
            SyncVersionLocked();
            ResetStateLocked();
            seenVersion = Interlocked.CompareExchange(ref resetVersion, 0, 0);
            EnsureReadyLocked(endpoint);
        }
    }

    public NeoRunResult Run(string endpoint, string code)
    {
        lock (rpcLock)
        {
            SyncVersionLocked();
            EnsureReadyLocked(endpoint);
            try
            {
                return CallToolLocked(endpoint, code);
            }
            catch (NeoException e)
            {
                if (!e.SessionExpired) throw;
                ResetStateLocked();
                EnsureReadyLocked(endpoint);
                return CallToolLocked(endpoint, code);
            }
        }
    }

    void SyncVersionLocked()
    {
        int v = Interlocked.CompareExchange(ref resetVersion, 0, 0);
        if (v != seenVersion)
        {
            ResetStateLocked();
            seenVersion = v;
        }
    }

    void ResetStateLocked()
    {
        sessionId = null;
        protocolVersion = null;
        runArgName = null;
        initialized = false;
    }

    void EnsureReadyLocked(string endpoint)
    {
        if (initialized && !string.IsNullOrEmpty(runArgName)) return;
        var initParams = new Dictionary<string, object>
        {
            { "protocolVersion", "2025-06-18" },
            { "capabilities", new Dictionary<string, object>() },
            { "clientInfo", new Dictionary<string, object> { { "name", "Cat Cursor" }, { "version", "1.7.0" } } }
        };
        Dictionary<string, object> initResult = PostRequestLocked(endpoint, "initialize", initParams, ProtocolTimeoutMs);
        object pv;
        if (initResult.TryGetValue("protocolVersion", out pv)) protocolVersion = pv as string;
        if (string.IsNullOrEmpty(protocolVersion)) protocolVersion = "2025-06-18";
        SendNotificationLocked(endpoint, "notifications/initialized", ProtocolTimeoutMs);
        Dictionary<string, object> listResult = PostRequestLocked(endpoint, "tools/list", new Dictionary<string, object>(), ProtocolTimeoutMs);
        object toolsObj;
        var tools = listResult.TryGetValue("tools", out toolsObj) ? toolsObj as object[] : null;
        if (tools == null) throw new NeoException("Neo не вернул список инструментов.");
        Dictionary<string, object> runTool = null;
        foreach (var item in tools)
        {
            var tool = item as Dictionary<string, object>;
            if (tool == null) continue;
            object name;
            if (tool.TryGetValue("name", out name) && string.Equals(name as string, "run", StringComparison.Ordinal))
            {
                runTool = tool;
                break;
            }
        }
        if (runTool == null) throw new NeoException("Neo не предоставляет инструмент run.");
        runArgName = DetectRunArgument(runTool);
        initialized = true;
    }

    static string DetectRunArgument(Dictionary<string, object> tool)
    {
        object schemaObj;
        var schema = tool.TryGetValue("inputSchema", out schemaObj) ? schemaObj as Dictionary<string, object> : null;
        if (schema == null) return "code";
        object propsObj;
        var props = schema.TryGetValue("properties", out propsObj) ? propsObj as Dictionary<string, object> : null;
        if (props == null || props.Count == 0) return "code";
        string[] preferred = { "code", "script", "source", "js", "javascript", "playwright", "input" };
        foreach (var key in preferred)
            if (props.ContainsKey(key)) return key;
        foreach (var key in props.Keys) return key;
        return "code";
    }

    NeoRunResult CallToolLocked(string endpoint, string code)
    {
        var arguments = new Dictionary<string, object> { { runArgName ?? "code", code } };
        var parameters = new Dictionary<string, object>
        {
            { "name", "run" },
            { "arguments", arguments }
        };
        Dictionary<string, object> result = PostRequestLocked(endpoint, "tools/call", parameters, RunTimeoutMs);
        return ExtractRunResult(result);
    }

    void SendNotificationLocked(string endpoint, string method, int timeoutMs)
    {
        var message = new Dictionary<string, object>
        {
            { "jsonrpc", "2.0" },
            { "method", method }
        };
        byte[] body = Serialize(message);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(sessionId)) headers["Mcp-Session-Id"] = sessionId;
        if (!string.IsNullOrEmpty(protocolVersion)) headers["MCP-Protocol-Version"] = protocolVersion;
        var request = new NeoHttpRequest
        {
            Method = "POST",
            Url = endpoint,
            Headers = headers,
            Body = body,
            TimeoutMs = timeoutMs,
            MaxBytes = 65536
        };
        NeoHttpResponse response = transport.Send(request);
        if (NeoHttpTransport.IsRedirectStatus(response.Status))
            throw new NeoException("перенаправление запрещено", response.Status);
        if (response.Status < 200 || response.Status >= 300)
            throw new NeoException("Neo ответил HTTP " + response.Status, response.Status);
    }

    Dictionary<string, object> PostRequestLocked(string endpoint, string method, Dictionary<string, object> parameters, int timeoutMs)
    {
        int id = ++nextId;
        var message = new Dictionary<string, object>
        {
            { "jsonrpc", "2.0" },
            { "id", id },
            { "method", method },
            { "params", parameters ?? new Dictionary<string, object>() }
        };
        byte[] body = Serialize(message);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(sessionId)) headers["Mcp-Session-Id"] = sessionId;
        if (!string.IsNullOrEmpty(protocolVersion)) headers["MCP-Protocol-Version"] = protocolVersion;
        var request = new NeoHttpRequest
        {
            Method = "POST",
            Url = endpoint,
            Headers = headers,
            Body = body,
            TimeoutMs = timeoutMs,
            MaxBytes = 1024 * 1024,
            ResponseId = id
        };
        NeoHttpResponse response = transport.Send(request);
        if (NeoHttpTransport.IsRedirectStatus(response.Status))
            throw new NeoException("перенаправление запрещено", response.Status);
        string sessionHeader;
        if (response.Headers != null && response.Headers.TryGetValue("Mcp-Session-Id", out sessionHeader) &&
            !string.IsNullOrEmpty(sessionHeader))
            sessionId = sessionHeader;
        if (response.Status < 200 || response.Status >= 300)
        {
            string remote = ExtractRemoteError(response.Body, response.ContentType);
            string messageText = "Neo ответил HTTP " + response.Status + (remote.Length > 0 ? ": " + remote : "");
            throw new NeoException(messageText, response.Status);
        }
        byte[] responseBody = response.Body ?? new byte[0];
        if (responseBody.Length > 1024 * 1024) throw new NeoException("слишком большой ответ Neo");
        if (responseBody.Length == 0) throw new NeoException("пустой ответ Neo");
        string contentType = (response.ContentType ?? "").Trim();
        Dictionary<string, object> envelope;
        if (contentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase))
            envelope = FindSseResponse(responseBody, id);
        else if (contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) ||
                 (contentType.Length == 0 && LooksLikeJson(responseBody)))
            envelope = FindJsonResponse(responseBody, id);
        else
            throw new NeoException("неожиданный тип ответа Neo");
        if (envelope == null) throw new NeoException("Neo не вернул ответ на запрос");
        object version;
        if (!envelope.TryGetValue("jsonrpc", out version) || !string.Equals(version as string, "2.0", StringComparison.Ordinal))
            throw new NeoException("некорректный ответ JSON-RPC от Neo");
        object errorObj;
        if (envelope.TryGetValue("error", out errorObj) && errorObj != null)
        {
            var error = errorObj as Dictionary<string, object>;
            string errorMessage = "ошибка Neo";
            int code = 0;
            if (error != null)
            {
                object m;
                if (error.TryGetValue("message", out m)) errorMessage = m as string ?? errorMessage;
                object c;
                if (error.TryGetValue("code", out c))
                {
                    try { code = Convert.ToInt32(c, CultureInfo.InvariantCulture); } catch { }
                }
            }
            throw new NeoException(errorMessage, response.Status, code);
        }
        object resultObj;
        if (!envelope.TryGetValue("result", out resultObj))
            throw new NeoException("ответ Neo без result");
        var result = resultObj as Dictionary<string, object>;
        if (result == null) throw new NeoException("некорректный result от Neo");
        return result;
    }

    static byte[] Serialize(Dictionary<string, object> message)
    {
        var js = new JavaScriptSerializer { MaxJsonLength = 256 * 1024, RecursionLimit = 16 };
        return Encoding.UTF8.GetBytes(js.Serialize(message));
    }

    static bool LooksLikeJson(byte[] body)
    {
        if (body == null) return false;
        for (int i = 0; i < body.Length && i < 64; i++)
        {
            byte b = body[i];
            if (b == ' ' || b == '\t' || b == '\r' || b == '\n' || b == 0xEF || b == 0xBB || b == 0xBF) continue;
            return b == '{' || b == '[';
        }
        return false;
    }

    static string ExtractRemoteError(byte[] body, string contentType)
    {
        if (body == null || body.Length == 0 || body.Length > 65536) return "";
        try
        {
            string text = Encoding.UTF8.GetString(body).Trim('\uFEFF', ' ', '\r', '\n', '\t');
            if (text.StartsWith("{", StringComparison.Ordinal))
            {
                var js = new JavaScriptSerializer { MaxJsonLength = 65536, RecursionLimit = 16 };
                var d = js.DeserializeObject(text) as Dictionary<string, object>;
                if (d != null)
                {
                    object errObj;
                    if (d.TryGetValue("error", out errObj))
                    {
                        var err = errObj as Dictionary<string, object>;
                        if (err != null)
                        {
                            object m;
                            if (err.TryGetValue("message", out m) && m is string) return CleanRemote(m as string);
                        }
                        else if (errObj is string) return CleanRemote(errObj as string);
                    }
                    object msg;
                    if (d.TryGetValue("message", out msg) && msg is string) return CleanRemote(msg as string);
                }
            }
            return CleanRemote(text);
        }
        catch { return ""; }
    }

    static string CleanRemote(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder();
        foreach (char raw in text)
        {
            char c = char.IsControl(raw) || char.IsWhiteSpace(raw) ? ' ' : raw;
            if ((c >= '\u200B' && c <= '\u200F') || (c >= '\u202A' && c <= '\u202E')) continue;
            sb.Append(c);
            if (sb.Length >= 160) break;
        }
        return sb.ToString().Trim();
    }

    static Dictionary<string, object> FindJsonResponse(byte[] body, int expectedId)
    {
        object parsed = ParseJson(Encoding.UTF8.GetString(StripBom(body)));
        return SelectEnvelope(parsed, expectedId);
    }

    static byte[] StripBom(byte[] body)
    {
        if (body != null && body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF)
        {
            var result = new byte[body.Length - 3];
            Buffer.BlockCopy(body, 3, result, 0, result.Length);
            return result;
        }
        return body ?? new byte[0];
    }

    static Dictionary<string, object> FindSseResponse(byte[] body, int expectedId)
    {
        string text = Encoding.UTF8.GetString(StripBom(body));
        var data = new StringBuilder();
        int events = 0;
        int start = 0;
        while (start <= text.Length)
        {
            int nl = text.IndexOf('\n', start);
            string line = nl < 0 ? text.Substring(start) : text.Substring(start, nl - start);
            if (line.EndsWith("\r", StringComparison.Ordinal)) line = line.Substring(0, line.Length - 1);
            if (nl < 0) start = text.Length + 1;
            else start = nl + 1;
            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    if (++events > 256) throw new NeoException("слишком много событий Neo");
                    string payload = data.ToString().TrimEnd('\n');
                    data.Length = 0;
                    if (payload.Length > 0)
                    {
                        object parsed = ParseJson(payload);
                        var found = SelectEnvelope(parsed, expectedId);
                        if (found != null) return found;
                    }
                }
                if (nl < 0) break;
                continue;
            }
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                string value = line.Substring(5);
                if (value.StartsWith(" ", StringComparison.Ordinal)) value = value.Substring(1);
                data.Append(value).Append('\n');
                if (data.Length > 900000) throw new NeoException("слишком большое событие Neo");
            }
            if (nl < 0) break;
        }
        if (data.Length > 0)
        {
            string payload = data.ToString().TrimEnd('\n');
            return SelectEnvelope(ParseJson(payload), expectedId);
        }
        return null;
    }

    static object ParseJson(string text)
    {
        try
        {
            text = (text ?? "").Trim('\uFEFF', ' ', '\r', '\n', '\t');
            if (text.Length == 0) return null;
            var js = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024, RecursionLimit = 32 };
            return js.DeserializeObject(text);
        }
        catch (Exception e)
        {
            throw new NeoException("некорректный JSON от Neo", 0, 0, e);
        }
    }

    static Dictionary<string, object> SelectEnvelope(object parsed, int expectedId)
    {
        var d = parsed as Dictionary<string, object>;
        if (d != null)
        {
            if (HasMatchingId(d, expectedId)) return d;
            return null;
        }
        var arr = parsed as object[];
        if (arr != null)
        {
            foreach (var item in arr)
            {
                var entry = item as Dictionary<string, object>;
                if (entry != null && HasMatchingId(entry, expectedId)) return entry;
            }
        }
        return null;
    }

    static bool HasMatchingId(Dictionary<string, object> d, int expectedId)
    {
        if (d == null || !d.ContainsKey("id")) return false;
        try { return Convert.ToInt64(d["id"], CultureInfo.InvariantCulture) == expectedId; }
        catch { return false; }
    }

    static NeoRunResult ExtractRunResult(Dictionary<string, object> result)
    {
        var output = new NeoRunResult();
        object isErrorObj;
        bool isError = result.TryGetValue("isError", out isErrorObj) && isErrorObj is bool && (bool)isErrorObj;
        var texts = new List<string>();
        object contentObj;
        var content = result.TryGetValue("content", out contentObj) ? contentObj as object[] : null;
        if (content != null)
        {
            foreach (var item in content)
            {
                var part = item as Dictionary<string, object>;
                if (part == null) continue;
                object typeObj, textObj;
                if (part.TryGetValue("type", out typeObj) && !string.Equals(typeObj as string, "text", StringComparison.Ordinal)) continue;
                if (part.TryGetValue("text", out textObj) && textObj is string)
                {
                    texts.Add((string)textObj);
                    if (JoinedLength(texts) > 200000) break;
                }
            }
        }
        string joined = string.Join("\n", texts.ToArray());
        if (joined.Length > 200000) joined = joined.Substring(0, 200000);
        if (isError)
        {
            string message = CleanRemote(joined);
            if (message.Length == 0) message = "инструмент run вернул ошибку";
            throw new NeoException(message);
        }
        object structuredObj;
        var structured = result.TryGetValue("structuredContent", out structuredObj) ? structuredObj as Dictionary<string, object> : null;
        Dictionary<string, object> data = null;
        string raw = joined;
        if (structured != null)
        {
            data = structured;
            if (joined.Length == 0 && !structured.ContainsKey("text")) raw = "";
        }
        if (data == null && joined.Trim().Length > 0)
        {
            object parsed = null;
            try
            {
                var js = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024, RecursionLimit = 32 };
                // Neo may append a session hint after the JSON string returned by run.
                var payload = joined.Trim();
                int newline = payload.IndexOf('\n');
                if (newline > 0 && payload[0] == '"') payload = payload.Substring(0,newline).TrimEnd();
                parsed = js.DeserializeObject(payload);
                if (parsed is string)
                {
                    string inner = (string)parsed;
                    if (inner.TrimStart().StartsWith("{", StringComparison.Ordinal))
                        parsed = js.DeserializeObject(inner.Trim());
                }
            }
            catch { parsed = null; }
            data = parsed as Dictionary<string, object>;
            if (data == null && parsed is string) raw = (string)parsed;
        }
        if (data != null)
        {
            object okObj;
            if (data.TryGetValue("ok", out okObj) && okObj is bool && !(bool)okObj)
            {
                object errObj;
                string err = data.TryGetValue("error", out errObj) ? CleanRemote(errObj as string) : "";
                throw new NeoException(err.Length > 0 ? err : "инструмент run вернул ошибку");
            }
            output.TaskId = StringField(data, "taskId", 128);
            output.Title = StringField(data, "title", 300);
            output.Url = StringField(data, "url", 2048);
            object textObj;
            if (data.TryGetValue("text", out textObj))
            {
                output.Text = TextValue(textObj, 60000);
                if (output.Text.Length == 0 && raw.Length > 0) output.Text = Cap(raw, 60000);
            }
            else if (raw.Length > 0) output.Text = Cap(raw, 60000);
        }
        else
        {
            output.Text = Cap(raw ?? "", 60000);
        }
        return output;
    }

    static int JoinedLength(List<string> texts)
    {
        int total = 0;
        foreach (var t in texts) total += t == null ? 0 : t.Length;
        return total;
    }

    static string StringField(Dictionary<string, object> data, string key, int max)
    {
        object value;
        if (!data.TryGetValue(key, out value)) return "";
        string s = value as string;
        return s == null ? "" : Cap(s, max);
    }

    static string Cap(string text, int max)
    {
        if (text == null) return "";
        if (text.Length <= max) return text;
        if (max <= 1) return text.Substring(0, max);
        return text.Substring(0, max - 1).TrimEnd() + "…";
    }

    static string TextValue(object value, int max)
    {
        if (value == null) return "";
        string s = value as string;
        if (s != null) return Cap(s, max);
        var d = value as Dictionary<string, object>;
        if (d != null)
        {
            string[] keys = { "text", "markdown", "content", "value" };
            foreach (var key in keys)
            {
                object v;
                if (d.TryGetValue(key, out v))
                {
                    string text = TextValue(v, max);
                    if (text.Length > 0) return text;
                }
            }
            return "";
        }
        var arr = value as object[];
        if (arr != null)
        {
            var sb = new StringBuilder();
            foreach (var item in arr)
            {
                string part = TextValue(item, max);
                if (part.Length == 0) continue;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(part);
                if (sb.Length >= max) break;
            }
            return Cap(sb.ToString(), max);
        }
        return Cap(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "", max);
    }
}
