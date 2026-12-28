using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

/// Focused checks for PetMemory. Everything runs in a temporary folder; no live assistant data is touched.
internal static class PetMemoryTests
{
    public static void Run()
    {
        string note;
        if (!Run(out note)) throw new InvalidOperationException("PetMemory self-test failed: " + note);
    }

    public static bool Run(out string note)
    {
        var failures = new List<string>();
        int passed = 0, total = 0;
        void Check(string name, bool ok, string detail = null)
        {
            total++;
            if (ok) passed++;
            else failures.Add(detail == null ? name : name + " [" + detail + "]");
        }

        string root = Path.Combine(Path.GetTempPath(), "catcursor-memory-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            RunChecks(root, Check);
        }
        catch (Exception e)
        {
            total++;
            failures.Add("unexpected exception: " + e.GetType().Name + ": " + e.Message);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }

        note = passed + "/" + total + " passed" + (failures.Count > 0 ? "; failed: " + string.Join(", ", failures) : "");
        return failures.Count == 0;
    }

    static string Dir(string root, string name)
    {
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    static void RunChecks(string root, Action<string, bool, string> check)
    {
        void Check(string name, bool ok, string detail = null) { check(name, ok, detail); }

        // Unrelated text and help.
        PetMemory unrelatedMemory = new PetMemory(Dir(root, "unrelated"), null, null);
        string[] unrelated =
        {
            null, "", "   ", "привет", "как дела?", "найди файл", "запомнился сон", "удали файл",
            "напоминание через 5 минут", "забудь напоминание 2", "покажи файлы", "что ты думаешь о кофе"
        };
        string handledUnrelated = null;
        foreach (string text in unrelated)
        {
            string reply = unrelatedMemory.Handle(text);
            if (reply != null) handledUnrelated = text + " => " + reply;
        }
        Check("unrelated text is left to other modules", handledUnrelated == null, handledUnrelated);
        Check("help lists exact commands",
            PetMemory.Help.Contains("запомни:") && PetMemory.Help.Contains("забудь заметку 2") && PetMemory.Help.Contains("найди в памяти:") &&
            PetMemory.Help.Contains("\n") && unrelatedMemory.Handle("память: помощь") == PetMemory.Help &&
            unrelatedMemory.Handle("помощь по памяти") == PetMemory.Help);

        // Remember, list, dedup and restart.
        string basicDir = Dir(root, "basic");
        PetMemory basic = new PetMemory(basicDir, null, null);
        string r1 = basic.Handle("запомни: купить молоко");
        Check("remember returns an id", r1 != null && r1.Contains("#1") && r1.Contains("купить молоко"), r1);
        string r2 = basic.Handle("запомни, что я предпочитаю зелёный чай");
        Check("remember strips что and notices a preference", r2 != null && r2.Contains("#2") && r2.Contains("зелёный чай") && !r2.Contains("что"), r2);
        string r3 = basic.Handle("предпочтение: тёмная тема в редакторе");
        Check("explicit preference command", r3 != null && r3.Contains("#3"), r3);
        string duplicate = basic.Handle("запомни: купить молоко");
        Check("duplicate note is not stored twice", duplicate != null && duplicate.Contains("Уже") && duplicate.Contains("#1"), duplicate);
        string listed = basic.Handle("покажи заметки");
        Check("list shows notes and preference",
            listed != null && listed.Contains("#1") && listed.Contains("#2") && listed.Contains("#3") && listed.Contains("предпочтение") && listed.Contains("тёмная тема"), listed);
        Check("list aliases agree", basic.Handle("список заметок") == listed);
        Check("only the module json is written", File.Exists(Path.Combine(basicDir, "pet-memory.json")) && Directory.GetFiles(basicDir).Length == 1,
            string.Join(",", Directory.GetFiles(basicDir)));

        PetMemory basicRestart = new PetMemory(basicDir, null, null);
        string listedAfterRestart = basicRestart.Handle("покажи заметки");
        Check("notes survive restart",
            listedAfterRestart != null && listedAfterRestart.Contains("#1") && listedAfterRestart.Contains("купить молоко") && listedAfterRestart.Contains("#3") && listedAfterRestart.Contains("тёмная тема"), listedAfterRestart);
        string r4 = basicRestart.Handle("запомни: новая заметка");
        Check("ids continue after restart", r4 != null && r4.Contains("#4"), r4);

        // Selective forget, confirmation, wipe and restart.
        string forgetDir = Dir(root, "forget");
        int asked = 0;
        bool answer = false;
        PetMemory forget = new PetMemory(forgetDir, null, question => { asked++; return answer; });
        forget.Handle("запомни: один");
        forget.Handle("запомни: два");
        forget.Handle("запомни: три");
        answer = false;
        string denied = forget.Handle("забудь заметку 2");
        Check("forget asks for confirmation", asked == 1 && denied != null && denied.Contains("Отмена"), denied);
        Check("denied forget keeps the note", forget.Handle("покажи заметки").Contains("два"));
        answer = true;
        string deleted = forget.Handle("забудь 2");
        Check("confirmed forget removes only that note", deleted != null && deleted.Contains("Забыл") && deleted.Contains("#2"), deleted);
        string afterForgot = forget.Handle("покажи заметки");
        Check("other notes stay after selective forget",
            afterForgot != null && !afterForgot.Contains("#2") && afterForgot.Contains("#1") && afterForgot.Contains("#3") && afterForgot.Contains("один") && afterForgot.Contains("три"), afterForgot);
        string byText = forget.Handle("забудь: три");
        Check("forget by colon text", byText != null && byText.Contains("#3"), byText);
        string missing = forget.Handle("забудь 99");
        Check("unknown id is reported", missing != null && missing.Contains("не найдена"), missing);
        answer = false;
        int askedBeforeWipe = asked;
        string wipeDenied = forget.Handle("забудь всё");
        Check("wipe all needs confirmation", asked == askedBeforeWipe + 1 && wipeDenied != null && wipeDenied.Contains("Отмена") && forget.Handle("покажи заметки").Contains("один"), wipeDenied);
        answer = true;
        string wiped = forget.Handle("забудь всё");
        Check("confirmed wipe removes all notes", wiped != null && wiped.Contains("Удалено") && forget.Handle("покажи заметки").Contains("Заметок нет"), wiped);
        string remainder = forget.Handle("запомни: остаток");
        Check("ids are not reused after wipe", remainder != null && remainder.Contains("#4"), remainder);
        Check("deletions survive restart", new PetMemory(forgetDir, null, null).Handle("покажи заметки").Contains("остаток"));
        PetMemory noConfirm = new PetMemory(forgetDir, null, null);
        string noConfirmAnswer = noConfirm.Handle("забудь всё");
        Check("null confirm never deletes", noConfirmAnswer != null && noConfirmAnswer.Contains("Отмена") && noConfirm.Handle("покажи заметки").Contains("остаток"), noConfirmAnswer);
        PetMemory throwingConfirm = new PetMemory(forgetDir, null, question => { throw new InvalidOperationException("ui"); });
        string thrownAnswer = throwingConfirm.Handle("забудь всё");
        Check("throwing confirm is treated as no", thrownAnswer != null && thrownAnswer.Contains("Отмена") && throwingConfirm.Handle("покажи заметки").Contains("остаток"), thrownAnswer);

        // Retention and expiry.
        string expiryDir = Dir(root, "expiry");
        var notifications = new List<string>();
        bool notifyThrows = false;
        PetMemory expiry = new PetMemory(expiryDir, message => { notifications.Add(message); if (notifyThrows) throw new InvalidOperationException("toast"); }, null);
        expiry.Handle("запомни: молоко");
        expiry.Tick(DateTime.Now.AddDays(400), new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "catcursor" });
        Check("notes never expire without configured retention", expiry.Handle("покажи заметки").Contains("молоко"));
        string retentionSet = expiry.Handle("храни заметки 1 день");
        Check("retention is configurable", retentionSet != null && retentionSet.Contains("1"), retentionSet);
        expiry.Tick(DateTime.Now.AddHours(12), new HashSet<string>());
        Check("note is kept before retention ends", expiry.Handle("покажи заметки").Contains("молоко"));
        notifyThrows = true;
        bool tickSafe = true;
        try { expiry.Tick(DateTime.Now.AddDays(2), new HashSet<string>()); }
        catch (Exception e) { tickSafe = false; notifications.Add("tick threw " + e.GetType().Name); }
        Check("retention removes expired own notes and survives notify errors",
            tickSafe && expiry.Handle("покажи заметки").Contains("Заметок нет") && notifications.Count == 1 && notifications[0].Contains("срок"), string.Join("|", notifications));

        PetMemory expiryRestart = new PetMemory(expiryDir, null, null);
        Check("expiry survives restart", expiryRestart.Handle("покажи заметки").Contains("Заметок нет"));
        string fresh = expiryRestart.Handle("запомни: свежая");
        Check("retention persists across restart", fresh != null && fresh.Contains("#2"), fresh);
        expiryRestart.Tick(DateTime.Now.AddHours(12), new HashSet<string>());
        Check("new note is kept within persisted retention", expiryRestart.Handle("покажи заметки").Contains("свежая"));
        expiryRestart.Tick(DateTime.Now.AddDays(10), new HashSet<string>());
        Check("persisted retention expires later", expiryRestart.Handle("покажи заметки").Contains("Заметок нет"));
        expiryRestart.Handle("запомни: навсегда");
        string forever = expiryRestart.Handle("храни заметки бессрочно");
        expiryRestart.Tick(DateTime.Now.AddDays(4000), new HashSet<string>());
        Check("бессрочно disables expiry", forever != null && forever.Contains("бессрочно") && expiryRestart.Handle("покажи заметки").Contains("навсегда"), forever);
        string zeroDays = expiryRestart.Handle("храни заметки 0 дней");
        Check("zero days also disables expiry", zeroDays != null && zeroDays.Contains("бессрочно"), zeroDays);
        string altRetention = expiryRestart.Handle("срок хранения заметок: 30 дней");
        Check("retention alias works", altRetention != null && altRetention.Contains("30"), altRetention);

        // Search over notes and existing assistant history, with exclusions.
        string searchDir = Dir(root, "search");
        Directory.CreateDirectory(Path.Combine(searchDir, "chat"));
        Directory.CreateDirectory(Path.Combine(searchDir, "wiki"));
        Directory.CreateDirectory(Path.Combine(searchDir, "activity"));
        Directory.CreateDirectory(Path.Combine(searchDir, "advice"));
        File.WriteAllText(Path.Combine(searchDir, "chat", "2025-01-02.log"),
            "[10:00] user: Люблю кофе с корицей\n[10:01] assistant: Секрет: пароль от банка\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(searchDir, "wiki", "2025-01-02.md"), "## 10:05\nКофе помогает проснуться\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(searchDir, "activity", "2025-01-02.jsonl"), "{\"app\":\"CoffeeApp\",\"title\":\"Кофе и работа\"}\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(searchDir, "advice", "2025-01-02.jsonl"), "{\"advice\":\"Выпей кофе\"}\n", Encoding.UTF8);
        PetMemory search = new PetMemory(searchDir, null, null);
        search.Handle("запомни: кофе с корицей дома");
        string found = search.Handle("найди в памяти: кофе");
        Check("search finds notes and all history kinds",
            found != null && found.Contains("Заметка #1") && found.Contains("кофе с корицей дома") &&
            found.Contains("[чат 2025-01-02]") && found.Contains("Люблю кофе") &&
            found.Contains("[вики 2025-01-02]") && found.Contains("помогает проснуться") &&
            found.Contains("[активность 2025-01-02]") && found.Contains("CoffeeApp") &&
            found.Contains("[советы 2025-01-02]"), found);
        string foundCase = search.Handle("найди в памяти: КОФЕ");
        Check("search is case-insensitive", foundCase != null && foundCase.Contains("Люблю кофе") && foundCase.Contains("[вики"), foundCase);
        Check("search finds a note with multi-word query", search.Handle("найди в памяти: корицей дома").Contains("Заметка #1"));
        string exclusionAdded = search.Handle("не ищи в истории: пароль");
        Check("history exclusion can be added", exclusionAdded != null && exclusionAdded.Contains("пароль"), exclusionAdded);
        string excluded = search.Handle("найди в памяти: пароль");
        Check("excluded word is skipped in history", excluded != null && excluded.Contains("ничего не найдено") && !excluded.Contains("Секрет"), excluded);
        string exclusionList = search.Handle("покажи исключения из истории");
        Check("history exclusions are listed", exclusionList != null && exclusionList.Contains("пароль"), exclusionList);
        PetMemory searchRestart = new PetMemory(searchDir, null, null);
        Check("history exclusions survive restart", searchRestart.Handle("найди в памяти: пароль").Contains("ничего не найдено"));
        string exclusionRemoved = searchRestart.Handle("верни в историю: пароль");
        Check("history exclusion can be removed", exclusionRemoved != null && searchRestart.Handle("найди в памяти: пароль").Contains("Секрет"), exclusionRemoved);
        Check("removed exclusion stays removed after restart", new PetMemory(searchDir, null, null).Handle("найди в памяти: пароль").Contains("Секрет"));
        searchRestart.Handle("не ищи в истории: чат");
        string noChat = searchRestart.Handle("найди в памяти: кофе");
        Check("source exclusion skips only that history source", noChat != null && !noChat.Contains("[чат") && noChat.Contains("[вики"), noChat);
        searchRestart.Handle("верни в историю: чат");
        searchRestart.Handle("не ищи в истории: 2025-01-02.md");
        string noWikiFile = searchRestart.Handle("найди в памяти: кофе");
        Check("file exclusion skips that history file", noWikiFile != null && !noWikiFile.Contains("[вики"), noWikiFile);
        searchRestart.Handle("верни в историю: 2025-01-02.md");
        string regexQuery = searchRestart.Handle("найди в памяти: .*[(");
        Check("regex characters are literal in query", regexQuery != null && regexQuery.Contains("ничего не найдено"), regexQuery);
        string longQuery = searchRestart.Handle("найди в памяти: " + new string('я', 120));
        Check("overlong query is rejected", longQuery != null && longQuery.Contains("Слишком длинный"), longQuery);
        string shortQuery = searchRestart.Handle("найди в памяти: к");
        Check("one-letter query asks for more", shortQuery != null && shortQuery.Contains("минимум 2"), shortQuery);

        // Bounded search on a large history file.
        string boundedDir = Dir(root, "bounded");
        Directory.CreateDirectory(Path.Combine(boundedDir, "chat"));
        var bigHistory = new StringBuilder();
        for (int i = 0; i < 6000; i++) bigHistory.Append("[10:00] user: иголка номер ").Append(i).Append(" и длинный хвост текста\n");
        bigHistory.Append("[23:59] user: последняя иголка в конце\n");
        File.WriteAllText(Path.Combine(boundedDir, "chat", "2025-02-03.log"), bigHistory.ToString(), Encoding.UTF8);
        PetMemory bounded = new PetMemory(boundedDir, null, null);
        string boundedResult = bounded.Handle("найди в памяти: иголка");
        Check("history search result count is bounded",
            boundedResult != null && boundedResult.Length <= 3100 && boundedResult.Contains("показаны первые 8") && boundedResult.Split('\n').Length <= 11,
            (boundedResult ?? "").Length + " chars, " + ((boundedResult ?? "").Split('\n').Length) + " lines");
        string tailResult = bounded.Handle("найди в памяти: последняя");
        Check("large history tail is searched", tailResult != null && tailResult.Contains("последняя иголка в конце"), tailResult);

        // Nested assistant folder fallback.
        string nestedDir = Dir(root, "nested");
        Directory.CreateDirectory(Path.Combine(nestedDir, "assistant", "chat"));
        File.WriteAllText(Path.Combine(nestedDir, "assistant", "chat", "2025-03-04.log"), "[09:00] user: вложенная история\n", Encoding.UTF8);
        PetMemory nested = new PetMemory(nestedDir, null, null);
        Check("nested assistant history is found", nested.Handle("найди в памяти: вложенная").Contains("вложенная история"));
        nested.Handle("запомни: вложенная заметка");
        Check("nested layout still writes only the module json", Directory.GetFiles(nestedDir).Length == 1, string.Join(",", Directory.GetFiles(nestedDir)));

        // Hostile text, corrupt store and path-like exclusions.
        string hostileDir = Dir(root, "hostile");
        PetMemory hostile = new PetMemory(hostileDir, null, null);
        string hugeNote = hostile.Handle("запомни: " + new string('ж', 5000));
        Check("overlong note is rejected", hugeNote != null && hugeNote.Contains("Слишком длинная") && hostile.Handle("покажи заметки").Contains("Заметок нет"), hugeNote);
        string emptyNote = hostile.Handle("запомни:");
        Check("empty note asks for text", emptyNote != null && emptyNote.Contains("Что запомнить") && hostile.Handle("покажи заметки").Contains("Заметок нет"), emptyNote);
        string injection = "запомни: \"}; {\"x\":1}\n<script>alert(1)</script> ..\\..\\secret";
        string injectionAnswer = hostile.Handle(injection);
        string injectionList = hostile.Handle("покажи заметки");
        Check("hostile note is stored as one safe line",
            injectionAnswer != null && injectionList != null && injectionList.Contains("<script>alert(1)</script>") && injectionList.Contains("..\\..\\secret") && !injectionList.Contains("\n<script>"), injectionList);
        PetMemory hostileRestart = new PetMemory(hostileDir, null, null);
        Check("hostile note round-trips through JSON", hostileRestart.Handle("покажи заметки").Contains("<script>alert(1)</script>"));
        Check("hostile store wrote only its own json", Directory.GetFiles(hostileDir).Length == 1);
        Check("huge unrelated text returns null", hostileRestart.Handle(new string('а', 100000)) == null);
        string hugeCommand = hostileRestart.Handle("не ищи в истории: " + new string('б', 9000));
        Check("huge handled command is bounded", hugeCommand != null && hugeCommand.Contains("слишком длинная"), hugeCommand);
        string pathTerm = hostileRestart.Handle("не ищи в истории: ..\\..\\Windows\\System32");
        Check("path-like exclusion stays a plain term", pathTerm != null && pathTerm.Contains("System32") && Directory.GetFiles(hostileDir).Length == 1, pathTerm);

        string corruptDir = Dir(root, "corrupt");
        File.WriteAllText(Path.Combine(corruptDir, "pet-memory.json"), "{not json", Encoding.UTF8);
        PetMemory corrupt = new PetMemory(corruptDir, null, null);
        Check("corrupt store starts empty", corrupt.Handle("покажи заметки").Contains("Заметок нет"));
        string healed = corrupt.Handle("запомни: после сбоя");
        Check("corrupt store is rewritten safely", healed != null && new PetMemory(corruptDir, null, null).Handle("покажи заметки").Contains("после сбоя"), healed);
    }
}
