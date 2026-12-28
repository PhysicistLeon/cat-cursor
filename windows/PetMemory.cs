using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

/// Explicit notes and preferences, plus a bounded search over the assistant's own history.
internal sealed class PetMemory
{
    public const string Help =
        "Память (примеры команд):\n" +
        "запомни: купить молоко\n" +
        "предпочтение: тёмная тема в редакторе\n" +
        "покажи заметки\n" +
        "забудь заметку 2\n" +
        "забудь всё\n" +
        "найди в памяти: молоко\n" +
        "храни заметки 30 дней\n" +
        "храни заметки бессрочно\n" +
        "не ищи в истории: пароль\n" +
        "покажи исключения из истории\n" +
        "верни в историю: пароль";

    const string FileName = "pet-memory.json";
    const string RememberPrefix = "запомни";
    const string SavePrefix = "сохрани в памяти";
    const string PreferencePrefix = "предпочтение";
    const string ForgetPrefix = "забудь";
    const string DeleteNotePrefix = "удали заметку";
    const string SearchPrefix = "найди в памяти";
    const string SearchByPrefix = "поиск по памяти";
    const string SearchInPrefix = "поиск в памяти";
    const string RecallPrefix = "вспомни";
    const string RetentionPrefix = "храни заметки";
    const string RetentionAltPrefix = "срок хранения заметок";
    const string ExcludePrefix = "не ищи в истории";
    const string ExcludeAltPrefix = "исключи из истории";
    const string IncludePrefix = "верни в историю";
    const string IncludeAltPrefix = "убери исключение";

    const int MaxInput = 4000;
    const int MaxNoteLength = 1000;
    const int MaxNotes = 500;
    const int MaxExclusions = 50;
    const int MaxExclusionLength = 80;
    const int MaxSearchQuery = 100;
    const int MaxSearchResults = 8;
    const int MaxSearchFiles = 24;
    const int MaxFileBytes = 96 * 1024;
    const int MaxTotalBytes = 384 * 1024;
    const int MaxFileLines = 250;
    const int MaxTotalLines = 1000;
    const int MaxLineLength = 2000;
    const int MaxOutput = 3000;
    const int MaxListNotes = 20;
    const int MaxListText = 300;
    const int MaxRetentionDays = 3650;
    const int MaxStoreBytes = 4 * 1024 * 1024;

    sealed class Note
    {
        public int id;
        public string text = "";
        public string kind = "заметка";
        public long created;
    }

    sealed class Store
    {
        public int nextId = 1;
        public int retentionDays = 0;
        public List<Note> notes = new List<Note>();
        public List<string> excluded = new List<string>();
    }

    sealed class HistoryFile
    {
        public string Path, Name, SourceKey, SourceLabel, DateLabel;
        public DateTime Stamp;
        public bool IsArchive;
    }

    readonly object gate = new object();
    readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = MaxStoreBytes };
    readonly string dir, file, historyRoot;
    readonly Action<string> notify;
    readonly Func<string, bool> confirm;
    Store data = new Store();

    public PetMemory(string dir, Action<string> notify, Func<string, bool> confirm)
    {
        this.dir = (dir ?? "").Trim();
        this.notify = notify;
        this.confirm = confirm;
        file = this.dir.Length > 0 ? Path.Combine(this.dir, FileName) : "";
        historyRoot = ResolveHistoryRoot(this.dir);
        lock (gate) Load();
    }

    static string ResolveHistoryRoot(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "";
        try
        {
            if (HasHistoryFolder(dir)) return dir;
            string nested = Path.Combine(dir, "assistant");
            if (Directory.Exists(nested) && HasHistoryFolder(nested)) return nested;
        }
        catch (Exception e) when (!(e is OutOfMemoryException)) { }
        return dir;
    }

    static bool HasHistoryFolder(string dir)
    {
        return Directory.Exists(Path.Combine(dir, "chat")) || Directory.Exists(Path.Combine(dir, "wiki")) ||
               Directory.Exists(Path.Combine(dir, "activity")) || Directory.Exists(Path.Combine(dir, "advice"));
    }

    /// Handles only explicit memory commands; unrelated text is left to the shared dispatcher.
    public string Handle(string text)
    {
        try
        {
            string raw = TrimInput(text);
            if (raw.Length == 0) return null;
            if (raw.Length > MaxInput) return HandleOversized(raw);

            string tight = raw.Length <= 240 ? Tight(raw) : null;
            if (tight != null)
            {
                if (IsHelpPhrase(tight)) return Help;
                if (IsForgetAllPhrase(tight)) return ForgetAll();
                if (IsListNotesPhrase(tight)) return ListNotes();
                if (IsListExclusionsPhrase(tight)) return ListExclusions();
            }

            string rest;
            if (MatchPrefix(raw, RememberPrefix, out rest, false)) return Remember(rest, false);
            if (MatchPrefix(raw, SavePrefix, out rest, false)) return Remember(rest, false);
            if (MatchPrefix(raw, PreferencePrefix, out rest, false)) return Remember(rest, true);

            if (MatchPrefix(raw, ForgetPrefix, out rest, true)) return Forget(rest, HasExplicitDelimiter(raw, ForgetPrefix), false);
            if (MatchPrefix(raw, DeleteNotePrefix, out rest, true)) return Forget(rest, true, true);

            if (MatchPrefix(raw, SearchPrefix, out rest, false)) return Search(rest);
            if (MatchPrefix(raw, SearchByPrefix, out rest, false)) return Search(rest);
            if (MatchPrefix(raw, SearchInPrefix, out rest, false)) return Search(rest);
            if (MatchPrefix(raw, RecallPrefix, out rest, false)) return Search(rest);

            if (MatchPrefix(raw, RetentionPrefix, out rest, true)) return SetRetention(rest);
            if (MatchPrefix(raw, RetentionAltPrefix, out rest, true)) return SetRetention(rest);

            if (MatchPrefix(raw, ExcludePrefix, out rest, false)) return AddExclusion(rest);
            if (MatchPrefix(raw, ExcludeAltPrefix, out rest, false)) return AddExclusion(rest);
            if (MatchPrefix(raw, IncludePrefix, out rest, false)) return RemoveExclusion(rest);
            if (MatchPrefix(raw, IncludeAltPrefix, out rest, false)) return RemoveExclusion(rest);

            return null;
        }
        catch (Exception e) when (!(e is OutOfMemoryException))
        {
            return "Память: не удалось выполнить команду.";
        }
    }

    string HandleOversized(string raw)
    {
        if (HasPrefix(raw, RememberPrefix, false) || HasPrefix(raw, SavePrefix, false) || HasPrefix(raw, PreferencePrefix, false))
            return "Слишком длинная заметка (максимум " + MaxNoteLength + " символов).";
        if (HasPrefix(raw, SearchPrefix, false) || HasPrefix(raw, SearchByPrefix, false) || HasPrefix(raw, SearchInPrefix, false) || HasPrefix(raw, RecallPrefix, false))
            return "Слишком длинный запрос (максимум " + MaxSearchQuery + " символов).";
        if (HasPrefix(raw, ForgetPrefix, true) || HasPrefix(raw, DeleteNotePrefix, true) || HasPrefix(raw, RetentionPrefix, true) ||
            HasPrefix(raw, RetentionAltPrefix, true) || HasPrefix(raw, ExcludePrefix, false) || HasPrefix(raw, ExcludeAltPrefix, false) ||
            HasPrefix(raw, IncludePrefix, false) || HasPrefix(raw, IncludeAltPrefix, false))
            return "Команда памяти слишком длинная.";
        return null;
    }

    /// Expires old notes according to the configured retention. Only this module's own notes are touched.
    public void Tick(DateTime now, HashSet<string> running)
    {
        int removed = 0;
        lock (gate)
        {
            if (data.retentionDays <= 0 || data.notes.Count == 0) return;
            long retentionTicks = TimeSpan.FromDays(data.retentionDays).Ticks;
            var keep = new List<Note>(data.notes.Count);
            foreach (Note note in data.notes)
            {
                bool expired = false;
                if (note.created > 0 && now.Ticks >= note.created)
                {
                    long age = now.Ticks - note.created;
                    if (age >= retentionTicks) expired = true;
                }
                if (expired) removed++; else keep.Add(note);
            }
            if (removed == 0) return;
            List<Note> old = data.notes;
            data.notes = keep;
            if (!Save())
            {
                data.notes = old;
                removed = 0;
            }
        }
        if (removed > 0) Notify("Память: истёк срок хранения заметок (удалено " + removed + ").");
    }

    public static void SelfTest()
    {
        Exception failure = null;
        var thread = new System.Threading.Thread(() =>
        {
            try { PetMemoryTests.Run(); }
            catch (Exception e) { failure = e; }
        });
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(30))) throw new TimeoutException("PetMemory self-test did not finish within 30 seconds.");
        if (failure != null) throw new InvalidOperationException(failure.Message, failure);
    }

    string Remember(string payload, bool preference)
    {
        if (!preference && StartsWithWord(payload, "что"))
        {
            int i = 3;
            while (i < payload.Length && (char.IsWhiteSpace(payload[i]) || payload[i] == ':' || payload[i] == ',')) i++;
            payload = payload.Substring(i);
        }
        string text = CleanTo(payload, MaxNoteLength + 1);
        if (text.Length > MaxNoteLength) return "Слишком длинная заметка (максимум " + MaxNoteLength + " символов).";
        if (text.Length == 0) return "Что запомнить? Пример: запомни: купить молоко";
        string kind = preference ? "предпочтение" : KindFor(text);
        lock (gate)
        {
            foreach (Note note in data.notes)
                if (string.Equals(note.text, text, StringComparison.OrdinalIgnoreCase))
                    return "Уже в памяти (#" + note.id + "): " + Shorten(note.text, 200);
            if (data.notes.Count >= MaxNotes)
                return "Достигнут предел заметок (" + MaxNotes + "). Удалите лишние командой: забудь заметку N";
            var added = new Note { id = data.nextId++, text = text, kind = kind, created = DateTime.Now.Ticks };
            data.notes.Add(added);
            if (!Save())
            {
                data.notes.Remove(added);
                data.nextId--;
                return "Не удалось сохранить память.";
            }
            return "Запомнил (#" + added.id + "): " + Shorten(text, 200);
        }
    }

    string ForgetAll()
    {
        int count;
        lock (gate) count = data.notes.Count;
        if (count == 0) return "Заметок нет.";
        if (!Ask("Удалить все заметки (" + count + ")?")) return "Отмена.";
        lock (gate)
        {
            int actual = data.notes.Count;
            if (actual == 0) return "Заметок нет.";
            data.notes.Clear();
            if (!Save()) return "Не удалось сохранить память.";
            return "Удалено заметок: " + actual + ".";
        }
    }

    string Forget(string rest, bool explicitForm, bool deletePrefix)
    {
        int id;
        if (TryParseNoteId(rest, out id))
        {
            string text;
            lock (gate)
            {
                Note found = data.notes.FirstOrDefault(n => n.id == id);
                if (found == null) return "Заметка #" + id + " не найдена.";
                text = found.text;
            }
            if (!Ask("Удалить заметку #" + id + " «" + Shorten(text, 80) + "»?")) return "Отмена.";
            return RemoveNote(id);
        }

        string query = CleanTo(StripQuotes(rest), MaxNoteLength + 1);
        if (query.Length == 0) return "Укажите номер заметки. Пример: забудь заметку 2";
        if (query.Length > MaxNoteLength) return explicitForm || deletePrefix ? "Заметка не найдена." : null;
        if (string.Equals(query, "заметку", StringComparison.OrdinalIgnoreCase) || string.Equals(query, "заметка", StringComparison.OrdinalIgnoreCase))
            return "Укажите номер заметки. Пример: забудь заметку 2";

        int targetId = -1;
        string targetText = null;
        string problem = null;
        lock (gate)
        {
            List<Note> exact = data.notes.Where(n => string.Equals(n.text, query, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count == 1)
            {
                targetId = exact[0].id;
                targetText = exact[0].text;
            }
            else if (exact.Count > 1)
            {
                problem = "Найдено несколько заметок. Укажите номер: " + Ids(exact);
            }
            else if (explicitForm || deletePrefix)
            {
                List<Note> partial = data.notes.Where(n => n.text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (partial.Count == 1)
                {
                    targetId = partial[0].id;
                    targetText = partial[0].text;
                }
                else if (partial.Count > 1) problem = "Найдено несколько заметок. Укажите номер: " + Ids(partial);
                else problem = "Заметка не найдена: " + Shorten(query, 80);
            }
        }
        if (problem != null) return problem;
        if (targetId < 0) return null;
        if (!Ask("Удалить заметку #" + targetId + " «" + Shorten(targetText, 80) + "»?")) return "Отмена.";
        return RemoveNote(targetId);
    }

    string RemoveNote(int id)
    {
        lock (gate)
        {
            int index = data.notes.FindIndex(n => n.id == id);
            if (index < 0) return "Заметка уже удалена.";
            string text = data.notes[index].text;
            data.notes.RemoveAt(index);
            if (!Save()) return "Не удалось сохранить память.";
            return "Забыл (#" + id + "): " + Shorten(text, 120);
        }
    }

    string ListNotes()
    {
        lock (gate)
        {
            if (data.notes.Count == 0) return "Заметок нет. Пример: запомни: купить молоко";
            int total = data.notes.Count;
            int skip = Math.Max(0, total - MaxListNotes);
            var sb = new StringBuilder();
            sb.Append(total > MaxListNotes ? "Заметки (показаны последние " + MaxListNotes + " из " + total + "):" : "Заметки (" + total + "):");
            int shown = 0;
            for (int i = skip; i < total; i++)
            {
                string line = "\n" + FormatNote(data.notes[i], MaxListText);
                if (sb.Length + line.Length > MaxOutput) break;
                sb.Append(line);
                shown++;
            }
            if (shown < total - skip) sb.Append("\n…");
            return sb.ToString();
        }
    }

    string Search(string rest)
    {
        string query = CleanTo(StripQuotes(rest), MaxSearchQuery + 1);
        if (query.Length == 0) return "Что найти? Пример: найди в памяти: молоко";
        if (query.Length > MaxSearchQuery) return "Слишком длинный запрос (максимум " + MaxSearchQuery + " символов).";
        if (query.Length < 2) return "Уточните запрос (минимум 2 символа).";

        List<Note> notes;
        List<string> exclusions;
        lock (gate)
        {
            notes = data.notes.ToList();
            exclusions = data.excluded.ToList();
        }

        var results = new List<string>();
        int noteLimit = Math.Min(4, MaxSearchResults);
        foreach (Note note in notes)
        {
            if (results.Count >= noteLimit) break;
            if (!Matches(note.text, query)) continue;
            results.Add("Заметка #" + note.id + ": " + Snippet(note.text, query, 180));
        }
        if (results.Count < MaxSearchResults) SearchHistory(query, exclusions, results);

        if (results.Count == 0) return "В памяти и истории ничего не найдено по запросу «" + Shorten(query, 60) + "».";
        var sb = new StringBuilder();
        sb.Append("Найдено по запросу «").Append(Shorten(query, 60)).Append("»:");
        foreach (string result in results) sb.Append('\n').Append(result);
        if (results.Count >= MaxSearchResults) sb.Append("\n(показаны первые " + MaxSearchResults + ")");
        string output = sb.ToString();
        if (output.Length > MaxOutput) output = output.Substring(0, MaxOutput - 1) + "…";
        return output;
    }

    void SearchHistory(string query, List<string> exclusions, List<string> results)
    {
        List<HistoryFile> files = CollectHistoryFiles(exclusions);
        long totalBytes = 0;
        int linesSeen = 0;
        foreach (HistoryFile f in files)
        {
            if (results.Count >= MaxSearchResults || linesSeen >= MaxTotalLines) break;
            long length;
            try { length = new FileInfo(f.Path).Length; } catch (Exception e) when (!(e is OutOfMemoryException)) { continue; }
            long budget = Math.Min(length, (long)MaxFileBytes);
            if (totalBytes + budget > MaxTotalBytes) break;
            totalBytes += budget;

            List<string> lines = ReadTailLines(f.Path, MaxFileBytes, MaxFileLines);
            foreach (string raw in lines)
            {
                if (results.Count >= MaxSearchResults || linesSeen >= MaxTotalLines) break;
                linesSeen++;
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string line = CleanTo(raw, MaxLineLength);
                if (line.Length == 0) continue;
                bool excluded = false;
                foreach (string term in exclusions)
                {
                    if (line.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0) { excluded = true; break; }
                }
                if (excluded) continue;
                if (!Matches(line, query)) continue;
                results.Add("[" + f.SourceLabel + " " + f.DateLabel + "] " + Snippet(line, query, 160));
            }
        }
    }

    List<HistoryFile> CollectHistoryFiles(List<string> exclusions)
    {
        var files = new List<HistoryFile>();
        string root = historyRoot;
        if (string.IsNullOrEmpty(root)) return files;
        AddHistoryFiles(files, Path.Combine(root, "chat"), "chat", "чат", "*.log", false);
        AddHistoryFiles(files, Path.Combine(root, "chat", "archive"), "chat", "чат", "*.log", true);
        AddHistoryFiles(files, Path.Combine(root, "wiki"), "wiki", "вики", "*.md", false);
        AddHistoryFiles(files, Path.Combine(root, "activity"), "activity", "активность", "*.jsonl", false);
        AddHistoryFiles(files, Path.Combine(root, "advice"), "advice", "советы", "*.jsonl", false);
        AddHistoryFiles(files, Path.Combine(root, "advice"), "advice", "советы", "*.log", false);

        var allowed = new List<HistoryFile>();
        foreach (HistoryFile f in files)
        {
            if (SourceExcluded(f.SourceKey, exclusions)) continue;
            bool skip = false;
            foreach (string term in exclusions)
            {
                if (f.IsArchive && (string.Equals(term, "archive", StringComparison.OrdinalIgnoreCase) || string.Equals(term, "архив", StringComparison.OrdinalIgnoreCase)))
                {
                    skip = true; break;
                }
                if (f.Name.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0) { skip = true; break; }
            }
            if (!skip) allowed.Add(f);
        }
        allowed.Sort((a, b) =>
        {
            int byName = string.Compare(b.Name, a.Name, StringComparison.OrdinalIgnoreCase);
            return byName != 0 ? byName : b.Stamp.CompareTo(a.Stamp);
        });
        if (allowed.Count > MaxSearchFiles) allowed.RemoveRange(MaxSearchFiles, allowed.Count - MaxSearchFiles);
        return allowed;
    }

    static void AddHistoryFiles(List<HistoryFile> files, string folder, string key, string label, string pattern, bool archive)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            foreach (string path in Directory.GetFiles(folder, pattern, SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists) continue;
                    files.Add(new HistoryFile
                    {
                        Path = path, Name = info.Name, SourceKey = key, SourceLabel = label,
                        Stamp = info.LastWriteTimeUtc, IsArchive = archive, DateLabel = DateLabel(info)
                    });
                }
                catch (Exception e) when (!(e is OutOfMemoryException)) { }
            }
        }
        catch (Exception e) when (!(e is OutOfMemoryException)) { }
    }

    static string DateLabel(FileInfo info)
    {
        string name = info.Name;
        if (name.Length >= 10)
        {
            DateTime date;
            if (DateTime.TryParseExact(name.Substring(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        return info.LastWriteTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    static bool SourceExcluded(string key, List<string> exclusions)
    {
        foreach (string term in exclusions)
        {
            switch (key)
            {
                case "chat":
                    if (Eq(term, "chat") || Eq(term, "чат") || Eq(term, "переписка")) return true;
                    break;
                case "wiki":
                    if (Eq(term, "wiki") || Eq(term, "вики")) return true;
                    break;
                case "activity":
                    if (Eq(term, "activity") || Eq(term, "активность")) return true;
                    break;
                case "advice":
                    if (Eq(term, "advice") || Eq(term, "советы")) return true;
                    break;
            }
        }
        return false;
    }

    string SetRetention(string rest)
    {
        string value = rest.Trim();
        if (value.Length == 0) return "Укажите срок. Пример: храни заметки 30 дней";
        if (value.StartsWith("бессрочно", StringComparison.OrdinalIgnoreCase) || value.StartsWith("вечно", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("всегда", StringComparison.OrdinalIgnoreCase))
        {
            lock (gate)
            {
                data.retentionDays = 0;
                if (!Save()) return "Не удалось сохранить память.";
            }
            return "Заметки хранятся бессрочно.";
        }

        int digits = 0;
        while (digits < value.Length && value[digits] >= '0' && value[digits] <= '9') digits++;
        if (digits == 0) return "Укажите срок в днях. Пример: храни заметки 30 дней";
        int days;
        if (!int.TryParse(value.Substring(0, digits), NumberStyles.None, CultureInfo.InvariantCulture, out days))
            return "Укажите срок в днях. Пример: храни заметки 30 дней";
        string unit = value.Substring(digits).Trim().ToLowerInvariant();
        if (unit.EndsWith(".", StringComparison.Ordinal)) unit = unit.Substring(0, unit.Length - 1).Trim();
        bool unitOk = unit.Length == 0 || unit == "д" || unit == "дн" || unit == "дня" || unit == "дней" || unit == "день" ||
                      unit == "сут" || unit == "сутки" || unit == "суток";
        if (!unitOk) return "Укажите срок в днях. Пример: храни заметки 30 дней";
        if (days < 0 || days > MaxRetentionDays) return "Срок хранения: от 0 до " + MaxRetentionDays + " дней.";

        lock (gate)
        {
            data.retentionDays = days;
            if (!Save()) return "Не удалось сохранить память.";
        }
        return days == 0 ? "Заметки хранятся бессрочно." : "Срок хранения заметок: " + days + " дн.";
    }

    string AddExclusion(string rest)
    {
        string term = CleanTo(StripQuotes(rest), MaxExclusionLength + 1);
        if (term.Length == 0) return "Что исключить из поиска по истории? Пример: не ищи в истории: пароль";
        if (term.Length > MaxExclusionLength) return "Слишком длинное исключение (максимум " + MaxExclusionLength + " символов).";
        lock (gate)
        {
            foreach (string existing in data.excluded)
                if (string.Equals(existing, term, StringComparison.OrdinalIgnoreCase))
                    return "Уже исключено: " + term;
            if (data.excluded.Count >= MaxExclusions)
                return "Достигнут предел исключений (" + MaxExclusions + "). Уберите лишнее командой: убери исключение: слово";
            data.excluded.Add(term);
            if (!Save())
            {
                data.excluded.RemoveAt(data.excluded.Count - 1);
                return "Не удалось сохранить память.";
            }
            return "Исключено из поиска по истории: " + term;
        }
    }

    string RemoveExclusion(string rest)
    {
        string term = CleanTo(StripQuotes(rest), MaxExclusionLength + 1);
        if (term.Length == 0) return "Что вернуть в поиск? Пример: верни в историю: пароль";
        if (term.Length > MaxExclusionLength) return "Слишком длинное исключение (максимум " + MaxExclusionLength + " символов).";
        lock (gate)
        {
            int index = data.excluded.FindIndex(x => string.Equals(x, term, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return "Такого исключения нет: " + term;
            string removed = data.excluded[index];
            data.excluded.RemoveAt(index);
            if (!Save()) return "Не удалось сохранить память.";
            return "Снова в поиске по истории: " + removed;
        }
    }

    string ListExclusions()
    {
        lock (gate)
        {
            if (data.excluded.Count == 0) return "Исключений из истории нет.";
            var sb = new StringBuilder("Исключения из истории (" + data.excluded.Count + "):");
            foreach (string term in data.excluded)
            {
                string line = "\n• " + term;
                if (sb.Length + line.Length > MaxOutput) { sb.Append("\n…"); break; }
                sb.Append(line);
            }
            return sb.ToString();
        }
    }

    void Load()
    {
        var loaded = new Store();
        try
        {
            if (file.Length == 0 || !File.Exists(file)) { data = loaded; return; }
            var info = new FileInfo(file);
            if (info.Length <= 0 || info.Length > MaxStoreBytes) { data = loaded; return; }
            string raw = File.ReadAllText(file, Encoding.UTF8);
            var root = json.Deserialize<Dictionary<string, object>>(raw);
            if (root != null)
            {
                loaded.nextId = Math.Max(1, IntOf(root, "nextId", 1));
                loaded.retentionDays = Clamp(IntOf(root, "retentionDays", 0), 0, MaxRetentionDays);
                var seenIds = new HashSet<int>();
                if (root.TryGetValue("notes", out object rawNotes) && rawNotes is System.Collections.IEnumerable noteItems && !(rawNotes is string))
                {
                    foreach (object item in noteItems)
                    {
                        if (loaded.notes.Count >= MaxNotes) break;
                        var d = item as Dictionary<string, object>;
                        if (d == null) continue;
                        string text = CleanTo(StrOf(d, "text"), MaxNoteLength);
                        if (text.Length == 0) continue;
                        int id = IntOf(d, "id", 0);
                        if (id <= 0 || !seenIds.Add(id)) { id = loaded.nextId; seenIds.Add(id); }
                        if (id >= loaded.nextId) loaded.nextId = id + 1;
                        long created = LongOf(d, "created", 0);
                        if (created < 0 || created > DateTime.MaxValue.Ticks) created = 0;
                        loaded.notes.Add(new Note { id = id, text = text, kind = Eq(StrOf(d, "kind"), "предпочтение") ? "предпочтение" : "заметка", created = created });
                    }
                }
                if (root.TryGetValue("excluded", out object rawExcluded) && rawExcluded is System.Collections.IEnumerable excludedItems && !(rawExcluded is string))
                {
                    foreach (object item in excludedItems)
                    {
                        if (loaded.excluded.Count >= MaxExclusions) break;
                        string term = CleanTo(item as string, MaxExclusionLength);
                        if (term.Length == 0) continue;
                        if (!loaded.excluded.Any(x => string.Equals(x, term, StringComparison.OrdinalIgnoreCase))) loaded.excluded.Add(term);
                    }
                }
            }
        }
        catch (Exception e) when (!(e is OutOfMemoryException))
        {
            loaded = new Store();
        }
        data = loaded;
    }

    bool Save()
    {
        if (file.Length == 0) return false;
        try
        {
            var notes = new List<Dictionary<string, object>>(data.notes.Count);
            foreach (Note note in data.notes)
            {
                notes.Add(new Dictionary<string, object>
                {
                    { "id", note.id }, { "text", note.text }, { "kind", note.kind }, { "created", note.created }
                });
            }
            var root = new Dictionary<string, object>
            {
                { "version", 1 }, { "nextId", data.nextId }, { "retentionDays", data.retentionDays },
                { "notes", notes.ToArray() }, { "excluded", data.excluded.ToArray() }
            };
            File.WriteAllText(file, json.Serialize(root), new UTF8Encoding(false));
            return true;
        }
        catch (Exception e) when (!(e is OutOfMemoryException))
        {
            return false;
        }
    }

    static List<string> ReadTailLines(string path, int maxBytes, int maxLines)
    {
        var lines = new List<string>();
        try
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long start = stream.Length > maxBytes ? stream.Length - maxBytes : 0;
                if (start > 0) stream.Seek(start, SeekOrigin.Begin);
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    bool partial = start > 0;
                    var queue = new Queue<string>(maxLines + 1);
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (partial) { partial = false; continue; }
                        if (line.Length > MaxLineLength) line = line.Substring(0, MaxLineLength);
                        queue.Enqueue(line);
                        if (queue.Count > maxLines) queue.Dequeue();
                    }
                    lines.AddRange(queue);
                }
            }
        }
        catch (Exception e) when (!(e is OutOfMemoryException)) { }
        return lines;
    }

    static bool Matches(string text, string query)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(query)) return false;
        if (text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (query.IndexOf(' ') < 0) return false;
        string[] tokens = query.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length <= 1 || tokens.Length > 6) return false;
        foreach (string token in tokens)
            if (text.IndexOf(token, StringComparison.OrdinalIgnoreCase) < 0) return false;
        return true;
    }

    static string Snippet(string text, string query, int max)
    {
        string s = text ?? "";
        if (s.Length <= max) return s;
        int index = query != null && query.Length > 0 ? s.IndexOf(query, StringComparison.OrdinalIgnoreCase) : -1;
        if (index < 0 && query != null)
        {
            foreach (string token in query.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                index = s.IndexOf(token, StringComparison.OrdinalIgnoreCase);
                if (index >= 0) break;
            }
        }
        if (index < 0) index = 0;
        int start = Math.Max(0, index - max / 3);
        if (start + max > s.Length) start = s.Length - max;
        string part = s.Substring(start, max).Trim();
        if (start > 0) part = "…" + part;
        if (start + max < s.Length) part = part + "…";
        return part;
    }

    static string FormatNote(Note note, int maxText)
    {
        string when = FormatTicks(note.created);
        string kind = string.Equals(note.kind, "предпочтение", StringComparison.OrdinalIgnoreCase) ? " [предпочтение]" : "";
        return "#" + note.id + (when.Length > 0 ? " [" + when + "]" : "") + kind + " " + Shorten(note.text, maxText);
    }

    static string FormatTicks(long ticks)
    {
        try
        {
            if (ticks > 0 && ticks <= DateTime.MaxValue.Ticks) return new DateTime(ticks).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
        catch (ArgumentException) { }
        return "";
    }

    static string KindFor(string text)
    {
        if (text.StartsWith("предпочтение", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("я предпочитаю", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("мне нравится", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("я люблю", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("я не люблю", StringComparison.OrdinalIgnoreCase))
            return "предпочтение";
        return "заметка";
    }

    static string Ids(List<Note> notes)
    {
        return string.Join(", ", notes.Select(n => "#" + n.id));
    }

    static bool TryParseNoteId(string rest, out int id)
    {
        id = 0;
        string s = rest.Trim();
        if (s.Length <= 40)
        {
            string lower = s.ToLowerInvariant();
            foreach (string word in new[] { "заметку", "заметка", "запись", "номер" })
            {
                if (lower.StartsWith(word, StringComparison.Ordinal) &&
                    (lower.Length == word.Length || char.IsWhiteSpace(lower[word.Length]) || lower[word.Length] == '#' || lower[word.Length] == '№' || lower[word.Length] == ':'))
                {
                    s = s.Substring(word.Length).Trim();
                    if (s.StartsWith(":", StringComparison.Ordinal)) s = s.Substring(1).Trim();
                    break;
                }
            }
        }
        if (s.StartsWith("#", StringComparison.Ordinal) || s.StartsWith("№", StringComparison.Ordinal)) s = s.Substring(1).Trim();
        s = s.TrimEnd('.', '!', '?', ';', ':').Trim();
        if (s.Length == 0) return false;
        int value = 0;
        foreach (char c in s)
        {
            if (c < '0' || c > '9') return false;
            if (value > 10000000) return false;
            value = value * 10 + (c - '0');
        }
        if (value <= 0) return false;
        id = value;
        return true;
    }

    static string StripQuotes(string s)
    {
        s = (s ?? "").Trim();
        if (s.Length >= 2)
        {
            char first = s[0], last = s[s.Length - 1];
            if ((first == '"' && last == '"') || (first == '\'' && last == '\'') || (first == '«' && last == '»') || (first == '“' && last == '”'))
                return s.Substring(1, s.Length - 2).Trim();
        }
        return s;
    }

    static string CleanTo(string s, int max)
    {
        if (string.IsNullOrEmpty(s) || max <= 0) return "";
        var sb = new StringBuilder(Math.Min(s.Length, max + 8));
        bool space = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\r' || c == '\n' || c == '\t' || char.IsControl(c) || c == '\uFEFF' || c == '\u200B' || c == '\u200C' || c == '\u200D' ||
                c == '\u200E' || c == '\u200F' || (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069') || c == '\u2028' || c == '\u2029')
            {
                if (sb.Length > 0) space = true;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                if (sb.Length > 0) space = true;
                continue;
            }
            if (space && sb.Length > 0)
            {
                if (sb.Length >= max) break;
                sb.Append(' ');
            }
            space = false;
            if (sb.Length >= max) break;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    static string Shorten(string s, int max)
    {
        s = s ?? "";
        if (s.Length <= max) return s;
        if (max <= 1) return s.Substring(0, Math.Max(0, max));
        return s.Substring(0, max - 1).TrimEnd() + "…";
    }

    static string TrimInput(string s)
    {
        if (s == null) return "";
        string t = s.Trim();
        int start = 0;
        while (start < t.Length && (t[start] == '\uFEFF' || t[start] == '\u200B' || t[start] == '\u200E' || t[start] == '\u200F')) start++;
        if (start > 0) t = t.Substring(start).Trim();
        return t;
    }

    static string Tight(string s)
    {
        string t = CleanTo(s, 200);
        return t.ToLowerInvariant().TrimEnd('.', '!', '?', ';', ':', ' ');
    }

    static bool IsHelpPhrase(string t)
    {
        return t == "память: помощь" || t == "память помощь" || t == "помощь по памяти" || t == "команды памяти" || t == "что умеет память";
    }

    static bool IsForgetAllPhrase(string t)
    {
        return t == "забудь всё" || t == "забудь все" || t == "забудь все заметки" || t == "забудь всю память" || t == "очисти память";
    }

    static bool IsListNotesPhrase(string t)
    {
        return t == "покажи заметки" || t == "покажи все заметки" || t == "покажи мои заметки" || t == "список заметок" ||
               t == "мои заметки" || t == "покажи память" || t == "что в памяти" || t == "что ты помнишь";
    }

    static bool IsListExclusionsPhrase(string t)
    {
        return t == "покажи исключения из истории" || t == "исключения из истории" || t == "исключения памяти" || t == "что исключено из истории";
    }

    static bool StartsWith(string s, string prefix)
    {
        return s.Length >= prefix.Length && string.Compare(s, 0, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) == 0;
    }

    static bool StartsWithWord(string s, string word)
    {
        if (s == null || !StartsWith(s, word)) return false;
        return s.Length == word.Length || char.IsWhiteSpace(s[word.Length]) || s[word.Length] == ':' || s[word.Length] == ',';
    }

    static bool IsBoundary(char c, bool allowDigit)
    {
        return char.IsWhiteSpace(c) || c == ':' || c == ',' || c == '.' || c == '!' || c == '?' || c == ';' || c == '-' || c == '—' || c == '–' ||
               (allowDigit && (c >= '0' && c <= '9' || c == '#' || c == '№'));
    }

    static bool HasPrefix(string s, string prefix, bool allowDigit)
    {
        if (!StartsWith(s, prefix)) return false;
        return s.Length == prefix.Length || IsBoundary(s[prefix.Length], allowDigit);
    }

    static bool MatchPrefix(string s, string prefix, out string rest, bool allowDigit)
    {
        rest = null;
        if (!HasPrefix(s, prefix, allowDigit)) return false;
        rest = s.Length == prefix.Length ? "" : StripLead(s.Substring(prefix.Length));
        return true;
    }

    static bool HasExplicitDelimiter(string s, string prefix)
    {
        if (!StartsWith(s, prefix)) return false;
        int i = prefix.Length;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i < s.Length && (s[i] == ':' || s[i] == ',');
    }

    static string StripLead(string s)
    {
        int i = 0;
        while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ':' || s[i] == ',' || s[i] == '-' || s[i] == '—' || s[i] == '–' || s[i] == ';')) i++;
        return i == 0 ? s : s.Substring(i);
    }

    static bool Eq(string a, string b)
    {
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    bool Ask(string question)
    {
        try { return confirm != null && confirm(question); }
        catch (Exception e) when (!(e is OutOfMemoryException)) { return false; }
    }

    void Notify(string message)
    {
        try { notify?.Invoke(message); }
        catch (Exception e) when (!(e is OutOfMemoryException)) { }
    }

    static int Clamp(int value, int min, int max)
    {
        return value < min ? min : (value > max ? max : value);
    }

    static string StrOf(Dictionary<string, object> d, string key)
    {
        if (d == null || !d.ContainsKey(key) || d[key] == null) return "";
        return Convert.ToString(d[key], CultureInfo.InvariantCulture) ?? "";
    }

    static int IntOf(Dictionary<string, object> d, string key, int fallback)
    {
        if (d == null || !d.ContainsKey(key) || d[key] == null) return fallback;
        try { return Convert.ToInt32(d[key], CultureInfo.InvariantCulture); }
        catch (Exception e) when (!(e is OutOfMemoryException)) { return fallback; }
    }

    static long LongOf(Dictionary<string, object> d, string key, long fallback)
    {
        if (d == null || !d.ContainsKey(key) || d[key] == null) return fallback;
        try { return Convert.ToInt64(d[key], CultureInfo.InvariantCulture); }
        catch (Exception e) when (!(e is OutOfMemoryException)) { return fallback; }
    }
}
