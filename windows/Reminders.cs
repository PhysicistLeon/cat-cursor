using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

/// Persistent Russian reminders: one-time, daily, weekly and process start/exit events.
internal sealed class Reminders
{
    public const string Help =
        "Напоминания:\n" +
        "напомни через 5 минут выпить чай\n" +
        "напомни в 18:00 позвонить маме\n" +
        "напомни завтра в 09:00 встреча\n" +
        "напомни 25.12 18:00 купить подарок\n" +
        "напомни каждый день в 08:00 зарядка\n" +
        "напомни по понедельникам в 10:00 планёрка\n" +
        "напомни при запуске chrome открыть почту\n" +
        "напомни при завершении chrome сохранить работу\n" +
        "напомни список\n" +
        "забудь 1";

    const string FileName = "reminders.json";
    const int RepeatGraceSeconds = 60;

    public sealed class Item
    {
        public int id;
        public string kind;       // once, daily, weekly, start, exit
        public string text;
        public long dueTicks;     // once: local due time
        public int timeMinutes;   // daily, weekly: minutes after midnight
        public int day;           // weekly: DayOfWeek
        public string process;    // start, exit: lower-case basename without .exe
    }

    public sealed class Saved
    {
        public int nextId = 1;
        public List<Item> items = new List<Item>();
    }

    static readonly string[] StartMarkers = { "при запуске", "при старте", "когда запустится", "когда откроется" };
    static readonly string[] ExitMarkers = { "при завершении", "при закрытии", "при выходе", "когда закроется", "когда завершится" };

    readonly string path;
    readonly Action<string> notify;
    readonly Func<string, bool> confirm;
    readonly JavaScriptSerializer json = new JavaScriptSerializer();
    readonly List<Item> items = new List<Item>();
    readonly Dictionary<int, DateTime> nextDue = new Dictionary<int, DateTime>();
    HashSet<string> lastRunning = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    int nextId = 1;
    DateTime clock;
    bool ticked;
    bool busy;

    public Reminders(string dir, Action<string> notify, Func<string, bool> confirm)
    {
        if (string.IsNullOrWhiteSpace(dir)) throw new ArgumentException("reminders directory is required", "dir");
        this.notify = notify;
        this.confirm = confirm;
        Directory.CreateDirectory(dir);
        path = Path.Combine(dir, FileName);
        clock = DateTime.Now;
        Load();
    }

    public static void SelfTest()
    {
        RemindersTests.Run();
    }

    public string Handle(string text)
    {
        if (text == null) return null;
        string raw = text.Trim();
        if (raw.Length == 0) return null;

        bool isList = raw.Equals("мои напоминания", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("список напоминаний", StringComparison.OrdinalIgnoreCase)
            || (HasWordPrefix(raw, "напоминания") && raw.Length == "напоминания".Length);
        bool isForget = HasWordPrefix(raw, "забудь");
        bool isRemind = HasWordPrefix(raw, "напомни");
        if (!isList && !isForget && !isRemind) return null;
        if (busy) return null;

        busy = true;
        try
        {
            if (isList) return ListText();
            if (isForget) return Forget(raw.Substring("забудь".Length));

            string rest = TrimCommandText(raw.Substring("напомни".Length));
            if (rest.Length == 0) return Help;
            string low = rest.ToLowerInvariant();
            if (low == "список" || low == "все" || low == "что" || low == "напоминания") return ListText();
            if (HasWordPrefix(rest, "забудь")) return Forget(rest.Substring("забудь".Length));
            return Create(rest);
        }
        finally { busy = false; }
    }

    public void Tick(DateTime now, HashSet<string> running)
    {
        if (busy) return;
        var notes = new List<string>();
        busy = true;
        try
        {
            var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (running != null)
                foreach (string name in running)
                {
                    string p = NormalizeProcess(name);
                    if (p.Length > 0) current.Add(p);
                }

            var fired = new List<Item>();
            bool dirty = false;

            if (!ticked)
            {
                // On (re)start: catch up overdue one-time reminders once; skip missed repeats.
                foreach (Item it in items)
                {
                    if (it.kind == "once")
                    {
                        if (it.dueTicks <= now.Ticks) { notes.Add(Notification(it.text)); fired.Add(it); }
                    }
                    else if (it.kind == "daily" || it.kind == "weekly")
                    {
                        nextDue[it.id] = NextOccurrence(it, now);
                    }
                }
                ticked = true;
                lastRunning = current;
            }
            else
            {
                foreach (Item it in items)
                {
                    if (it.kind == "once")
                    {
                        if (it.dueTicks <= now.Ticks) { notes.Add(Notification(it.text)); fired.Add(it); }
                    }
                    else if (it.kind == "daily" || it.kind == "weekly")
                    {
                        DateTime due;
                        if (!nextDue.TryGetValue(it.id, out due))
                        {
                            nextDue[it.id] = NextOccurrence(it, now);
                            continue;
                        }
                        if (due <= now)
                        {
                            if ((now - due).TotalSeconds <= RepeatGraceSeconds) notes.Add(Notification(it.text));
                            nextDue[it.id] = NextOccurrence(it, now);
                        }
                    }
                    else if (it.kind == "start" && !lastRunning.Contains(it.process) && current.Contains(it.process))
                    {
                        notes.Add(Notification(it.text));
                    }
                    else if (it.kind == "exit" && lastRunning.Contains(it.process) && !current.Contains(it.process))
                    {
                        notes.Add(Notification(it.text));
                    }
                }
                lastRunning = current;
            }

            foreach (Item it in fired)
            {
                items.Remove(it);
                nextDue.Remove(it.id);
                dirty = true;
            }
            clock = now;
            if (dirty) Save();
        }
        finally { busy = false; }

        if (notify != null)
            foreach (string note in notes) notify(note);
    }

    void Load()
    {
        try
        {
            if (!File.Exists(path)) return;
            Saved saved = json.Deserialize<Saved>(File.ReadAllText(path, Encoding.UTF8));
            if (saved == null) return;
            nextId = Math.Max(1, saved.nextId);
            if (saved.items == null) return;
            foreach (Item it in saved.items)
            {
                if (it == null || it.id <= 0 || string.IsNullOrWhiteSpace(it.text) || !ValidKind(it.kind)) continue;
                if (it.kind == "start" || it.kind == "exit")
                {
                    it.process = NormalizeProcess(it.process);
                    if (it.process.Length == 0) continue;
                }
                else if (it.kind == "daily" || it.kind == "weekly")
                {
                    if (it.timeMinutes < 0 || it.timeMinutes >= 1440) continue;
                    if (it.kind == "weekly" && (it.day < 0 || it.day > 6)) continue;
                }
                else if (it.kind == "once" && it.dueTicks <= DateTime.MinValue.Ticks) continue;
                items.Add(it);
                if (it.id >= nextId) nextId = it.id + 1;
            }
        }
        catch (Exception e) when (!(e is OutOfMemoryException))
        {
            items.Clear();
            nextId = 1;
        }
    }

    void Save()
    {
        string data = json.Serialize(new Saved { nextId = nextId, items = items });
        File.WriteAllText(path + ".new", data, new UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(path + ".new", path, null);
        else File.Move(path + ".new", path);
    }

    string ListText()
    {
        if (items.Count == 0) return "Напоминаний нет.";
        var sb = new StringBuilder("Напоминания:");
        foreach (Item it in items) sb.Append('\n').Append(Describe(it));
        return sb.ToString();
    }

    string Describe(Item it)
    {
        switch (it.kind)
        {
            case "once": return "#" + it.id + " " + new DateTime(it.dueTicks).ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture) + " — " + it.text;
            case "daily": return "#" + it.id + " каждый день в " + FormatTime(it.timeMinutes) + " — " + it.text;
            case "weekly": return "#" + it.id + " " + DayLabel(it.day) + " в " + FormatTime(it.timeMinutes) + " — " + it.text;
            case "start": return "#" + it.id + " при запуске " + it.process + " — " + it.text;
            case "exit": return "#" + it.id + " при завершении " + it.process + " — " + it.text;
            default: return "#" + it.id + " " + it.text;
        }
    }

    static string FormatTime(int minutes)
    {
        return (minutes / 60).ToString("00", CultureInfo.InvariantCulture) + ":" + (minutes % 60).ToString("00", CultureInfo.InvariantCulture);
    }

    static string DayLabel(int day)
    {
        switch ((DayOfWeek)day)
        {
            case DayOfWeek.Monday: return "по понедельникам";
            case DayOfWeek.Tuesday: return "по вторникам";
            case DayOfWeek.Wednesday: return "по средам";
            case DayOfWeek.Thursday: return "по четвергам";
            case DayOfWeek.Friday: return "по пятницам";
            case DayOfWeek.Saturday: return "по субботам";
            default: return "по воскресеньям";
        }
    }

    string Forget(string rest)
    {
        rest = TrimCommandText(rest);
        string low = rest.ToLowerInvariant();
        const string word = "напоминание";
        if (low.StartsWith(word, StringComparison.OrdinalIgnoreCase))
        {
            int n = word.Length;
            if (low.Length == n || char.IsWhiteSpace(low[n]) || low[n] == '#') rest = rest.Substring(n).TrimStart();
        }
        string num = rest.Trim();
        if (num.StartsWith("#", StringComparison.Ordinal)) num = num.Substring(1).Trim();
        int id;
        if (!int.TryParse(num, NumberStyles.None, CultureInfo.InvariantCulture, out id) || id <= 0)
            return "Укажите номер напоминания: забудь 1";
        Item item = items.Find(x => x.id == id);
        if (item == null) return "Напоминание #" + id + " не найдено.";
        string question = "Забыть напоминание #" + item.id + " «" + item.text + "»?";
        bool yes = false;
        if (confirm != null)
        {
            try { yes = confirm(question); }
            catch { yes = false; }
        }
        if (!yes) return "Отменено.";
        items.Remove(item);
        nextDue.Remove(item.id);
        Save();
        return "Напоминание #" + id + " забыто.";
    }

    string Create(string rest)
    {
        if (HasWordPrefix(rest, "через"))
        {
            string tail = TrimCommandText(rest.Substring("через".Length));
            TimeSpan span;
            string text;
            if (TryParseDuration(tail, out span, out text))
            {
                if (text.Length == 0) return TextMissing();
                return AddOnce(clock + span, text);
            }
            return Misunderstood();
        }

        string after;
        if (TryConsumeDailyPrefix(rest, out after))
        {
            int minutes;
            if (!TryTakeTime(ref after, out minutes)) return Misunderstood();
            string text = TrimCommandText(after);
            if (text.Length == 0) return TextMissing();
            return AddRepeating("daily", text, minutes, 0);
        }

        DayOfWeek weekday;
        if (TryConsumeWeeklyPrefix(rest, out weekday, out after))
        {
            int minutes;
            if (!TryTakeTime(ref after, out minutes)) return Misunderstood();
            string text = TrimCommandText(after);
            if (text.Length == 0) return TextMissing();
            return AddRepeating("weekly", text, minutes, (int)weekday);
        }

        string kind;
        if (TryConsumeProcessPrefix(rest, out kind, out after))
        {
            string procRaw, text;
            if (!SplitProcessAndText(after, out procRaw, out text)) return Misunderstood();
            procRaw = NormalizeProcess(procRaw);
            if (procRaw.Length == 0) return Misunderstood();
            if (text.Length == 0) return TextMissing();
            var it = new Item { id = nextId++, kind = kind, text = text, process = procRaw };
            items.Add(it);
            Save();
            return Added(it);
        }

        string work = rest;
        string[] dayWords = { "сегодня", "завтра", "послезавтра" };
        for (int i = 0; i < dayWords.Length; i++)
        {
            if (!HasWordPrefix(rest, dayWords[i])) continue;
            work = TrimCommandText(rest.Substring(dayWords[i].Length));
            int minutes;
            if (!TryTakeTime(ref work, out minutes)) return Misunderstood();
            string text = TrimCommandText(work);
            if (text.Length == 0) return TextMissing();
            DateTime due = clock.Date.AddDays(i).AddMinutes(minutes);
            if (due <= clock) return "Это время уже прошло.";
            return AddOnce(due, text);
        }

        work = rest;
        string token = TakeWord(ref work);
        int day, month, year;
        bool hasYear;
        if (TryParseDate(token, out day, out month, out year, out hasYear))
        {
            int minutes;
            if (!TryTakeTime(ref work, out minutes)) return Misunderstood();
            string text = TrimCommandText(work);
            if (text.Length == 0) return TextMissing();
            DateTime due = default(DateTime);
            if (hasYear)
            {
                if (!TryDateTime(year, month, day, minutes, out due)) return "Неверная дата.";
                if (due <= clock) return "Это время уже прошло.";
            }
            else
            {
                bool found = false;
                for (int add = 0; add <= 8; add++)
                {
                    if (TryDateTime(clock.Year + add, month, day, minutes, out due) && due > clock) { found = true; break; }
                }
                if (!found) return "Неверная дата.";
            }
            return AddOnce(due, text);
        }

        work = rest;
        token = TakeWord(ref work);
        bool hasV = token.Equals("в", StringComparison.OrdinalIgnoreCase) || token.Equals("во", StringComparison.OrdinalIgnoreCase);
        int ignored;
        if (hasV || TryParseTime(token, out ignored))
        {
            int minutes;
            string timeToken = token;
            if (hasV) timeToken = TakeWord(ref work);
            if (!TryParseTime(timeToken, out minutes)) return Misunderstood();
            string text = TrimCommandText(work);
            if (text.Length == 0) return TextMissing();
            DateTime due = clock.Date.AddMinutes(minutes);
            if (due <= clock) due = due.AddDays(1);
            return AddOnce(due, text);
        }

        return Misunderstood();
    }

    string AddOnce(DateTime due, string text)
    {
        var it = new Item { id = nextId++, kind = "once", text = text, dueTicks = due.Ticks };
        items.Add(it);
        Save();
        return Added(it);
    }

    string AddRepeating(string kind, string text, int minutes, int day)
    {
        var it = new Item { id = nextId++, kind = kind, text = text, timeMinutes = minutes, day = day };
        items.Add(it);
        nextDue[it.id] = NextOccurrence(it, clock);
        Save();
        return Added(it);
    }

    string Added(Item it) => "Напоминание #" + it.id + ": " + Describe(it).Substring(("#" + it.id + " ").Length);
    string Misunderstood() => "Не понял формат напоминания. Напиши «напомни список» или одно из примеров:\n" + Help;
    static string TextMissing() => "Не указан текст напоминания.";
    static string Notification(string text) => "Напоминание: " + text;

    static DateTime NextOccurrence(Item it, DateTime now)
    {
        if (it.kind == "daily")
        {
            DateTime cand = now.Date.AddMinutes(it.timeMinutes);
            if (cand <= now) cand = cand.AddDays(1);
            return cand;
        }
        if (it.kind == "weekly")
        {
            DateTime cand = now.Date.AddMinutes(it.timeMinutes);
            int diff = ((int)((DayOfWeek)it.day - now.DayOfWeek) + 7) % 7;
            cand = cand.AddDays(diff);
            if (cand <= now) cand = cand.AddDays(7);
            return cand;
        }
        return DateTime.MaxValue;
    }

    static bool TryConsumeDailyPrefix(string rest, out string remainder)
    {
        remainder = "";
        if (HasWordPrefix(rest, "каждый день"))
        {
            remainder = TrimCommandText(rest.Substring("каждый день".Length));
            return true;
        }
        if (HasWordPrefix(rest, "ежедневно"))
        {
            remainder = TrimCommandText(rest.Substring("ежедневно".Length));
            return true;
        }
        return false;
    }

    static bool TryConsumeWeeklyPrefix(string rest, out DayOfWeek day, out string remainder)
    {
        day = DayOfWeek.Monday;
        remainder = "";
        if (HasWordPrefix(rest, "по"))
        {
            string work = rest.Substring("по".Length).TrimStart();
            string token = TakeWord(ref work);
            if (!TryParseDay(token, out day)) return false;
            remainder = TrimCommandText(work);
            return true;
        }
        string prefix = HasWordPrefix(rest, "каждый") ? "каждый" : HasWordPrefix(rest, "каждую") ? "каждую" : null;
        if (prefix == null) return false;
        string tail = rest.Substring(prefix.Length).TrimStart();
        string word = TakeWord(ref tail);
        if (word.Equals("день", StringComparison.OrdinalIgnoreCase)) return false;
        if (!TryParseDay(word, out day)) return false;
        remainder = TrimCommandText(tail);
        return true;
    }

    static bool TryConsumeProcessPrefix(string rest, out string kind, out string remainder)
    {
        kind = "";
        remainder = "";
        foreach (string marker in StartMarkers)
        {
            if (!HasWordPrefix(rest, marker)) continue;
            kind = "start";
            remainder = TrimCommandText(rest.Substring(marker.Length));
            return true;
        }
        foreach (string marker in ExitMarkers)
        {
            if (!HasWordPrefix(rest, marker)) continue;
            kind = "exit";
            remainder = TrimCommandText(rest.Substring(marker.Length));
            return true;
        }
        return false;
    }

    static bool TryParseDay(string token, out DayOfWeek day)
    {
        string t = token.ToLowerInvariant().Trim('.', ',');
        day = DayOfWeek.Monday;
        if (t.StartsWith("понедельник", StringComparison.Ordinal)) day = DayOfWeek.Monday;
        else if (t.StartsWith("вторник", StringComparison.Ordinal)) day = DayOfWeek.Tuesday;
        else if (t.StartsWith("сред", StringComparison.Ordinal)) day = DayOfWeek.Wednesday;
        else if (t.StartsWith("четверг", StringComparison.Ordinal)) day = DayOfWeek.Thursday;
        else if (t.StartsWith("пятниц", StringComparison.Ordinal)) day = DayOfWeek.Friday;
        else if (t.StartsWith("суббот", StringComparison.Ordinal)) day = DayOfWeek.Saturday;
        else if (t.StartsWith("воскресен", StringComparison.Ordinal)) day = DayOfWeek.Sunday;
        else return false;
        return true;
    }

    static bool SplitProcessAndText(string s, out string processToken, out string text)
    {
        processToken = "";
        text = "";
        s = s.TrimStart();
        if (s.Length == 0) return false;
        string remainder;
        if (s[0] == '"' || s[0] == '«')
        {
            char close = s[0] == '"' ? '"' : '»';
            int end = s.IndexOf(close, 1);
            if (end > 1)
            {
                processToken = s.Substring(1, end - 1);
                remainder = s.Substring(end + 1);
            }
            else
            {
                processToken = TakeWord(ref s);
                remainder = s;
            }
        }
        else
        {
            int i = 0;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != ':') i++;
            processToken = s.Substring(0, i);
            remainder = s.Substring(i);
        }
        processToken = processToken.Trim().TrimEnd(',', ';');
        text = TrimCommandText(remainder);
        return processToken.Length > 0 && text.Length > 0;
    }

    static string NormalizeProcess(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string p = raw.Trim().Trim('"', '\'', '«', '»').Trim();
        if (p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) p = p.Substring(0, p.Length - 4);
        p = p.Trim().ToLowerInvariant();
        if (p.Length == 0 || p == "." || p == ".." || p.IndexOf('\\') >= 0 || p.IndexOf('/') >= 0) return "";
        foreach (char c in p) if (char.IsControl(c)) return "";
        return p;
    }

    static bool TryTakeTime(ref string rest, out int minutes)
    {
        minutes = 0;
        string work = rest.TrimStart();
        string token = TakeWord(ref work);
        if (token.Equals("в", StringComparison.OrdinalIgnoreCase) || token.Equals("во", StringComparison.OrdinalIgnoreCase))
            token = TakeWord(ref work);
        if (!TryParseTime(token, out minutes)) return false;
        rest = work;
        return true;
    }

    static bool TryParseTime(string token, out int minutes)
    {
        minutes = 0;
        if (string.IsNullOrEmpty(token)) return false;
        token = token.Trim().TrimEnd(',', ';', '!', '?', '.');
        int sep = token.IndexOf(':');
        if (sep < 0) sep = token.IndexOf('.');
        if (sep <= 0 || sep >= token.Length - 1) return false;
        string left = token.Substring(0, sep), right = token.Substring(sep + 1);
        if (left.Length > 2 || right.Length > 2 || left.Length == 0 || right.Length == 0) return false;
        if (right.IndexOf(':') >= 0 || right.IndexOf('.') >= 0) return false;
        int h, m;
        if (!int.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out h)) return false;
        if (!int.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out m)) return false;
        if (h > 23 || m > 59) return false;
        minutes = h * 60 + m;
        return true;
    }

    static bool TryParseDuration(string text, out TimeSpan span, out string tail)
    {
        span = TimeSpan.Zero;
        tail = "";
        string s = text.TrimStart();
        bool any = false;
        while (true)
        {
            string original = s;
            string work = s;
            if (work.StartsWith("и ", StringComparison.OrdinalIgnoreCase)) work = work.Substring(2).TrimStart();
            string num = TakeWord(ref work);
            int value;
            if (!int.TryParse(num, NumberStyles.None, CultureInfo.InvariantCulture, out value))
            {
                s = original;
                break;
            }
            string unit = TakeWord(ref work);
            if (value <= 0 || unit.Length == 0)
            {
                s = original;
                break;
            }
            string u = unit.ToLowerInvariant();
            long seconds;
            if (u.StartsWith("сек", StringComparison.Ordinal)) seconds = 1;
            else if (u.StartsWith("мин", StringComparison.Ordinal)) seconds = 60;
            else if (u.StartsWith("час", StringComparison.Ordinal) || u == "ч") seconds = 3600;
            else if (u.StartsWith("день", StringComparison.Ordinal) || u.StartsWith("дн", StringComparison.Ordinal) || u.StartsWith("ден", StringComparison.Ordinal) || u == "д") seconds = 86400;
            else if (u.StartsWith("недел", StringComparison.Ordinal) || u == "нед") seconds = 7 * 86400;
            else
            {
                s = original;
                break;
            }
            long total = (long)value * seconds;
            if (total > 10L * 365 * 86400) return false;
            span += TimeSpan.FromSeconds(total);
            any = true;
            s = work.TrimStart();
        }
        if (!any) return false;
        tail = TrimCommandText(s);
        return true;
    }

    static bool TryParseDate(string token, out int day, out int month, out int year, out bool hasYear)
    {
        day = 0;
        month = 0;
        year = 0;
        hasYear = false;
        if (string.IsNullOrEmpty(token)) return false;
        token = token.Trim().TrimEnd(',');
        if (token.IndexOf('-') >= 0)
        {
            string[] p = token.Split('-');
            if (p.Length != 3 || p[0].Length != 4) return false;
            if (!int.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out year)) return false;
            if (!int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out month)) return false;
            if (!int.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out day)) return false;
            if (p[1].Length > 2 || p[2].Length > 2) return false;
            hasYear = true;
        }
        else if (token.IndexOf('.') >= 0)
        {
            string[] p = token.Split('.');
            if (p.Length != 2 && p.Length != 3) return false;
            if (p[0].Length == 0 || p[0].Length > 2 || p[1].Length == 0 || p[1].Length > 2) return false;
            if (!int.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out day)) return false;
            if (!int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out month)) return false;
            if (p.Length == 3)
            {
                if (p[2].Length != 2 && p[2].Length != 4) return false;
                if (!int.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out year)) return false;
                if (p[2].Length == 2) year += 2000;
                hasYear = true;
            }
        }
        else return false;
        return month >= 1 && month <= 12 && day >= 1 && day <= 31;
    }

    static bool TryDateTime(int year, int month, int day, int minutes, out DateTime value)
    {
        value = default(DateTime);
        try
        {
            value = new DateTime(year, month, day, minutes / 60, minutes % 60, 0);
            return true;
        }
        catch (ArgumentOutOfRangeException) { return false; }
    }

    static bool ValidKind(string kind)
    {
        return kind == "once" || kind == "daily" || kind == "weekly" || kind == "start" || kind == "exit";
    }

    static bool HasWordPrefix(string text, string prefix)
    {
        if (string.IsNullOrEmpty(text) || !text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        if (text.Length == prefix.Length) return true;
        char c = text[prefix.Length];
        return char.IsWhiteSpace(c) || c == ':' || c == ',' || c == '.' || c == '!' || c == '?' || c == '—' || c == '-' || c == '–';
    }

    static string TakeWord(ref string s)
    {
        s = (s ?? "").TrimStart();
        if (s.Length == 0) return "";
        int i = 0;
        while (i < s.Length && !char.IsWhiteSpace(s[i])) i++;
        string word = s.Substring(0, i);
        s = s.Substring(i).TrimStart();
        return word;
    }

    static string TrimCommandText(string s)
    {
        if (s == null) return "";
        s = s.Trim();
        while (s.Length > 0 && ":—–-,;".IndexOf(s[0]) >= 0) s = s.Substring(1).TrimStart();
        return s.Trim();
    }
}
