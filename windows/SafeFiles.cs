using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

/// Scoped file commands for the assistant. Only user-picked local folders are reachable,
/// every mutation asks for confirmation, and deletes go to the Recycle Bin.
internal sealed class SafeFiles
{
    public const string Help =
        "Файлы — только выбранные папки; ссылки, жёсткие ссылки, маски и удаление папок запрещены.\n" +
        "файлы — справка\n" +
        "файлы добавить — выбрать папку\n" +
        "файлы папки — список папок\n" +
        "файлы отключить 1 — отозвать доступ\n" +
        "файлы список 1: — список файлов\n" +
        "файлы поиск 1: отчёт — поиск по имени\n" +
        "файлы создать 1:новая — создать папку\n" +
        "файлы копировать 1:отчёт.txt 1:копия.txt\n" +
        "файлы перенести 1:отчёт.txt 2:архив\\отчёт.txt\n" +
        "файлы переименовать 1:отчёт.txt итог.txt\n" +
        "файлы перезаписать 1:новый.txt 1:старый.txt — с резервной копией\n" +
        "файлы удалить 1:старый.txt — обратимо в карантин\n" +
        "Пути и фразы с пробелами — в кавычках; перед изменениями — подтверждение с точными путями.";

    const int MaxPathLength = 240;
    const int MaxListEntries = 200;
    const int MaxSearchResults = 50;
    const int MaxSearchVisited = 3000;
    const int MaxSearchDepth = 8;
    const int SearchMilliseconds = 300;
    const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;
    const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x400;
    const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;
    const uint FILE_SHARE_READ_WRITE_DELETE = 0x00000007;
    const uint OPEN_EXISTING = 3;
    const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    const int COPY_BUFFER = 81920;

    readonly string dataDir;
    readonly string statePath;
    readonly Action<string> notify;
    readonly Func<string, bool> confirm;
    readonly List<AccessRoot> roots = new List<AccessRoot>();
    int nextRootId = 1;
    int busy;
    int handedOff;

    /// Test seams; production uses the folder picker and the normal 8 MB copy threshold.
    internal Func<string> PickFolder;
    internal long LargeCopyThreshold = 8L * 1024 * 1024;

    public SafeFiles(string dir, Action<string> notify, Func<string, bool> confirm)
    {
        if (string.IsNullOrWhiteSpace(dir)) throw new ArgumentException("assistant data folder is required", "dir");
        dataDir = Path.GetFullPath(dir);
        if (!Directory.Exists(dataDir)) throw new DirectoryNotFoundException("assistant data folder not found: " + dataDir);
        statePath = Path.Combine(dataDir, "safe-files.json");
        this.notify = notify ?? (_ => { });
        this.confirm = confirm ?? (_ => false);
        LoadState();
    }

    /// Returns null for unrelated chat; any text starting with "файлы" is handled here.
    public string Handle(string text)
    {
        if (text == null) return null;
        string trimmed = text.Trim();
        if (trimmed.Length == 0) return null;

        string splitError;
        string[] words = SplitTokens(trimmed, out splitError);
        if (words.Length == 0) return null;
        if (!string.Equals(NormalizeCommand(words[0]), "файлы", StringComparison.Ordinal)) return null;

        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            return "Файлы: предыдущая операция ещё выполняется, повторите позже.";
        try
        {
            if (splitError != null) return "Файлы: " + splitError;
            if (words.Length == 1) return Help;
            switch (NormalizeCommand(words[1]))
            {
                case "справка":
                case "помощь":
                case "?":
                    return Help;
                case "добавить":
                    return DoAdd(words);
                case "папки":
                    return DoRoots(words);
                case "отключить":
                    return DoRevoke(words);
                case "список":
                    return DoList(words);
                case "поиск":
                    return DoSearch(words);
                case "создать":
                    return DoMkdir(words);
                case "копировать":
                    return DoCopy(words);
                case "перенести":
                    return DoMove(words);
                case "переименовать":
                    return DoRename(words);
                case "перезаписать":
                    return DoOverwrite(words);
                case "удалить":
                    return DoDelete(words);
                default:
                    return "Файлы: неизвестная команда. Напишите: файлы";
            }
        }
        catch (Exception e)
        {
            return "Файлы: ошибка — " + e.Message;
        }
        finally
        {
            if (Interlocked.Exchange(ref handedOff, 0) == 0)
                Interlocked.Exchange(ref busy, 0);
        }
    }

    /// The module has no scheduled work; file mutations run only from Handle.
    public void Tick(DateTime now, HashSet<string> running)
    {
    }

    public static void SelfTest()
    {
        string note;
        if (!SafeFilesTests.Run(out note)) throw new Exception("SafeFiles: " + note);
    }

    // ---------------------------------------------------------------------
    // Commands

    string DoAdd(string[] words)
    {
        if (words.Length != 2) return "Файлы: используйте: файлы добавить";
        string picked;
        try { picked = PickFolder != null ? PickFolder() : ShowFolderPicker(); }
        catch (Exception e) { return "Файлы: не удалось выбрать папку — " + e.Message; }
        if (string.IsNullOrWhiteSpace(picked)) return "Файлы: выбор папки отменён.";

        string canonical, error;
        if (!TryValidateRootPath(picked, out canonical, out error)) return "Файлы: " + error;
        AccessRoot existing = FindRootByPath(canonical);
        if (existing != null) return "Файлы: папка уже подключена [" + existing.Id + "]: " + existing.Path;

        ItemIdentity before;
        try { before = CaptureIdentity(canonical); }
        catch (Exception e) { return "Файлы: " + e.Message; }
        if (!before.Exists || !before.IsDirectory || before.IsReparse) return "Файлы: папка недоступна: " + canonical;

        if (!Ask("Подключить папку?\n" + canonical)) return "Файлы: подключение отменено.";

        string canonicalAfter;
        if (!TryValidateRootPath(canonical, out canonicalAfter, out error)) return "Файлы: " + error;
        if (!string.Equals(canonical, canonicalAfter, StringComparison.OrdinalIgnoreCase))
            return "Файлы: путь папки изменился после подтверждения; подключение отменено.";
        ItemIdentity after;
        try { after = CaptureIdentity(canonical); }
        catch (Exception e) { return "Файлы: " + e.Message; }
        if (!ItemIdentity.SameObject(before, after))
            return "Файлы: папка изменилась после подтверждения; подключение отменено.";

        int oldNext = nextRootId;
        var root = new AccessRoot { Id = nextRootId++, Path = canonical };
        roots.Add(root);
        try { SaveState(); }
        catch (Exception e)
        {
            roots.Remove(root);
            nextRootId = oldNext;
            return "Файлы: не удалось сохранить настройки — " + e.Message;
        }
        return "Файлы: папка подключена [" + root.Id + "]: " + canonical;
    }

    string DoRoots(string[] words)
    {
        if (words.Length != 2) return "Файлы: используйте: файлы папки";
        if (roots.Count == 0) return "Файлы: папки не подключены. Добавьте: файлы добавить";
        var sb = new StringBuilder("Файлы: подключённые папки:");
        foreach (AccessRoot root in roots) sb.Append("\n").Append(root.Id).Append(": ").Append(root.Path);
        return sb.ToString();
    }

    string DoRevoke(string[] words)
    {
        if (words.Length != 3) return "Файлы: используйте: файлы отключить 1";
        int id;
        if (!int.TryParse(words[2], NumberStyles.None, CultureInfo.InvariantCulture, out id))
            return "Файлы: укажите номер папки, например: файлы отключить 1";
        AccessRoot root = FindRoot(id);
        if (root == null) return "Файлы: папка " + id + " не подключена.";
        if (!Ask("Отозвать доступ к папке?\n" + root.Path)) return "Файлы: отзыв доступа отменён.";

        int index = roots.IndexOf(root);
        string path = root.Path;
        roots.RemoveAt(index);
        try { SaveState(); }
        catch (Exception e)
        {
            roots.Insert(index, root);
            return "Файлы: не удалось сохранить настройки — " + e.Message;
        }
        return "Файлы: доступ отозван [" + id + "]: " + path;
    }

    string DoList(string[] words)
    {
        if (words.Length != 3) return "Файлы: используйте: файлы список 1:";
        ResolvedPath rp;
        string error;
        if (!TryResolveInput(words[2], out rp, out error)) return "Файлы: " + error;
        ItemIdentity dirId;
        if (!TryCaptureDirectory(rp, out dirId, out error)) return "Файлы: " + error;

        var lines = new List<string>();
        int skipped = 0;
        bool more = false;
        try
        {
            foreach (FileSystemInfo info in new DirectoryInfo(rp.Canonical).EnumerateFileSystemInfos())
            {
                if (lines.Count >= MaxListEntries) { more = true; break; }
                try
                {
                    uint attrs;
                    bool exists;
                    if (!TryGetAttributes(info.FullName, out attrs, out exists) || !exists) continue;
                    if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0) { skipped++; continue; }
                    bool isDir = (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
                    if (isDir) lines.Add("[папка] " + info.Name);
                    else
                    {
                        long size = 0;
                        var fi = info as FileInfo;
                        if (fi != null) { try { size = fi.Length; } catch (IOException) { } }
                        lines.Add("[файл] " + info.Name + " (" + FormatSize(size) + ")");
                    }
                }
                catch (IOException) { skipped++; }
                catch (UnauthorizedAccessException) { skipped++; }
            }
        }
        catch (Exception e) { return "Файлы: не удалось прочитать папку — " + e.Message; }

        lines.Sort(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder("Файлы: ").Append(rp.Canonical);
        if (lines.Count == 0) sb.Append("\n(пусто)");
        else foreach (string line in lines) sb.Append("\n").Append(line);
        if (more) sb.Append("\nПоказаны первые ").Append(MaxListEntries).Append(".");
        if (skipped > 0) sb.Append("\nПропущено ссылок или недоступных элементов: ").Append(skipped).Append(".");
        return sb.ToString();
    }

    string DoSearch(string[] words)
    {
        if (words.Length < 4) return "Файлы: используйте: файлы поиск 1: отчёт";
        string query = string.Join(" ", words, 3, words.Length - 3);
        string error;
        if (!ValidateSearchQuery(query, out error)) return "Файлы: " + error;

        ResolvedPath rp;
        if (!TryResolveInput(words[2], out rp, out error)) return "Файлы: " + error;
        ItemIdentity dirId;
        if (!TryCaptureDirectory(rp, out dirId, out error)) return "Файлы: " + error;

        var results = new List<string>();
        var stack = new Stack<SearchDir>();
        stack.Push(new SearchDir { Path = rp.Canonical, Depth = 0 });
        var watch = Stopwatch.StartNew();
        int visited = 0, skipped = 0;
        bool limited = false;
        while (stack.Count > 0 && !limited)
        {
            if (results.Count >= MaxSearchResults || visited >= MaxSearchVisited || watch.ElapsedMilliseconds > SearchMilliseconds)
            {
                limited = true;
                break;
            }
            SearchDir current = stack.Pop();
            try
            {
                foreach (FileSystemInfo info in new DirectoryInfo(current.Path).EnumerateFileSystemInfos())
                {
                    visited++;
                    if (visited > MaxSearchVisited)
                    {
                        limited = true;
                        break;
                    }
                    if ((visited & 63) == 0 && watch.ElapsedMilliseconds > SearchMilliseconds)
                    {
                        limited = true;
                        break;
                    }
                    uint attrs;
                    bool exists;
                    try
                    {
                        if (!TryGetAttributes(info.FullName, out attrs, out exists) || !exists) continue;
                    }
                    catch (Exception) { skipped++; continue; }
                    if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0) { skipped++; continue; }
                    bool isDir = (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
                    if (info.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        results.Add((isDir ? "[папка] " : "[файл] ") + info.FullName);
                        if (results.Count >= MaxSearchResults) { limited = true; break; }
                    }
                    if (isDir && current.Depth < MaxSearchDepth)
                        stack.Push(new SearchDir { Path = info.FullName, Depth = current.Depth + 1 });
                }
            }
            catch (UnauthorizedAccessException) { skipped++; }
            catch (IOException) { skipped++; }
        }

        var sb = new StringBuilder("Файлы: поиск «").Append(query).Append("» в ").Append(rp.Canonical);
        if (results.Count == 0) sb.Append("\nНичего не найдено.");
        else foreach (string line in results) sb.Append("\n").Append(line);
        if (limited) sb.Append("\nПоиск остановлен по лимиту; уточните запрос или папку.");
        if (skipped > 0) sb.Append("\nПропущено ссылок или недоступных элементов: ").Append(skipped).Append(".");
        return sb.ToString();
    }

    string DoMkdir(string[] words)
    {
        if (words.Length != 3) return "Файлы: используйте: файлы создать 1:новая";
        string token = words[2];
        ResolvedPath rp;
        string parent, error;
        ItemIdentity rootId, parentId;
        if (!TryCaptureBase(token, out rp, out parent, out rootId, out parentId, out error)) return "Файлы: " + error;
        if (!TryEnsureMissingTarget(rp.Canonical, out error)) return "Файлы: " + error;

        if (!Ask("Создать папку?\n" + rp.Canonical)) return "Файлы: создание папки отменено.";

        ResolvedPath now;
        if (!TryRecheckBase(token, rp, rootId, parent, parentId, out now, out error)) return "Файлы: " + error;
        if (!TryEnsureMissingTarget(now.Canonical, out error)) return "Файлы: " + error;
        try
        {
            Directory.CreateDirectory(now.Canonical);
            ItemIdentity created;
            try { created = CaptureIdentity(now.Canonical); }
            catch (Exception e) { return "Файлы: папка не создана — " + e.Message; }
            if (!created.Exists || !created.IsDirectory || created.IsReparse)
                return "Файлы: папка не создана: " + now.Canonical;
            return "Файлы: папка создана: " + now.Canonical;
        }
        catch (Exception e) { return "Файлы: не удалось создать папку — " + e.Message; }
    }

    string DoCopy(string[] words)
    {
        if (words.Length != 4) return "Файлы: используйте: файлы копировать 1:отчёт.txt 1:копия.txt";
        string srcToken = words[2], dstToken = words[3];
        ResolvedPath src, dst;
        string srcParent, dstParent, error;
        ItemIdentity srcRootId, srcParentId, dstRootId, dstParentId;
        if (!TryCaptureBase(srcToken, out src, out srcParent, out srcRootId, out srcParentId, out error))
            return "Файлы: источник: " + error;
        if (!TryCaptureBase(dstToken, out dst, out dstParent, out dstRootId, out dstParentId, out error))
            return "Файлы: назначение: " + error;

        ItemIdentity srcId;
        if (!TryCaptureExistingFile(src, out srcId, out error)) return "Файлы: " + error;
        if (string.Equals(src.Canonical, dst.Canonical, StringComparison.OrdinalIgnoreCase))
            return "Файлы: источник и назначение совпадают.";
        if (!TryEnsureMissingTarget(dst.Canonical, out error)) return "Файлы: " + error;

        if (!Ask("Копировать файл?\nОткуда: " + src.Canonical + "\nКуда: " + dst.Canonical))
            return "Файлы: копирование отменено.";

        ResolvedPath srcNow, dstNow;
        if (!TryRecheckBase(srcToken, src, srcRootId, srcParent, srcParentId, out srcNow, out error)) return "Файлы: " + error;
        if (!TryRecheckBase(dstToken, dst, dstRootId, dstParent, dstParentId, out dstNow, out error)) return "Файлы: " + error;
        if (!TryRecheckExistingFile(srcNow.Canonical, srcId, out error)) return "Файлы: " + error;
        if (!TryEnsureMissingTarget(dstNow.Canonical, out error)) return "Файлы: " + error;

        if (srcId.Length > LargeCopyThreshold)
        {
            StartBackground(() => RunCopyJob(srcNow, srcRootId, srcParentId, srcId, dstNow, dstRootId, dstParentId));
            return "Файлы: копирование запущено: " + srcNow.Canonical + " → " + dstNow.Canonical;
        }

        if (!CopyFileCore(srcNow.Canonical, dstNow.Canonical, srcId, out error))
            return "Файлы: ошибка копирования — " + error;
        return "Файлы: скопировано: " + srcNow.Canonical + " → " + dstNow.Canonical;
    }

    string DoMove(string[] words)
    {
        if (words.Length != 4) return "Файлы: используйте: файлы перенести 1:отчёт.txt 1:архив\\отчёт.txt";
        string srcToken = words[2], dstToken = words[3];
        ResolvedPath src, dst;
        string srcParent, dstParent, error;
        ItemIdentity srcRootId, srcParentId, dstRootId, dstParentId;
        if (!TryCaptureBase(srcToken, out src, out srcParent, out srcRootId, out srcParentId, out error))
            return "Файлы: источник: " + error;
        if (!TryCaptureBase(dstToken, out dst, out dstParent, out dstRootId, out dstParentId, out error))
            return "Файлы: назначение: " + error;

        ItemIdentity srcId;
        if (!TryCaptureExistingFile(src, out srcId, out error)) return "Файлы: " + error;
        if (!TryEnsureMissingTarget(dst.Canonical, out error)) return "Файлы: " + error;
        if (!string.Equals(Path.GetPathRoot(src.Canonical), Path.GetPathRoot(dst.Canonical), StringComparison.OrdinalIgnoreCase))
            return "Файлы: перенос между дисками не поддерживается.";

        if (!Ask("Перенести файл?\nОткуда: " + src.Canonical + "\nКуда: " + dst.Canonical))
            return "Файлы: перенос отменён.";

        ResolvedPath srcNow, dstNow;
        if (!TryRecheckBase(srcToken, src, srcRootId, srcParent, srcParentId, out srcNow, out error)) return "Файлы: " + error;
        if (!TryRecheckBase(dstToken, dst, dstRootId, dstParent, dstParentId, out dstNow, out error)) return "Файлы: " + error;
        if (!TryRecheckExistingFile(srcNow.Canonical, srcId, out error)) return "Файлы: " + error;
        if (!TryEnsureMissingTarget(dstNow.Canonical, out error)) return "Файлы: " + error;
        try
        {
            File.Move(srcNow.Canonical, dstNow.Canonical);
            return "Файлы: перенесено: " + srcNow.Canonical + " → " + dstNow.Canonical;
        }
        catch (Exception e) { return "Файлы: не удалось перенести — " + e.Message; }
    }

    string DoRename(string[] words)
    {
        if (words.Length != 4) return "Файлы: используйте: файлы переименовать 1:отчёт.txt итог.txt";
        string srcToken = words[2], newName = words[3], error;
        if (!ValidateLeafName(newName, out error)) return "Файлы: недопустимое новое имя — " + error;

        ResolvedPath src;
        string srcParent;
        ItemIdentity srcRootId, srcParentId;
        if (!TryCaptureBase(srcToken, out src, out srcParent, out srcRootId, out srcParentId, out error))
            return "Файлы: " + error;
        ItemIdentity srcId;
        try { srcId = CaptureIdentity(src.Canonical); }
        catch (Exception e) { return "Файлы: " + e.Message; }
        if (!srcId.Exists) return "Файлы: файл или папка не найдены: " + src.Canonical;
        if (srcId.IsReparse) return "Файлы: ссылки и точки монтирования запрещены: " + src.Canonical;
        if (!srcId.IsDirectory && srcId.Links > 1) return "Файлы: Жёсткие ссылки запрещены: " + src.Canonical;

        string dstCanonical = srcParent + "\\" + newName;
        if (dstCanonical.Length > MaxPathLength) return "Файлы: слишком длинный путь.";
        if (string.Equals(dstCanonical, src.Canonical, StringComparison.OrdinalIgnoreCase))
            return "Файлы: новое имя совпадает с текущим.";
        if (!EnsureNoReparseUnderRoot(src.RootCanonical, dstCanonical, out error)) return "Файлы: " + error;
        if (!TryEnsureMissingTarget(dstCanonical, out error)) return "Файлы: " + error;

        var dst = new ResolvedPath { Canonical = dstCanonical, Root = src.Root, RootCanonical = src.RootCanonical, IsRoot = false };
        if (!Ask("Переименовать?\nБыло: " + src.Canonical + "\nСтанет: " + dstCanonical))
            return "Файлы: переименование отменено.";

        ResolvedPath srcNow;
        if (!TryRecheckBase(srcToken, src, srcRootId, srcParent, srcParentId, out srcNow, out error)) return "Файлы: " + error;
        ItemIdentity srcNowId;
        try { srcNowId = CaptureIdentity(srcNow.Canonical); }
        catch (Exception e) { return "Файлы: " + e.Message; }
        if (!ItemIdentity.SameFileState(srcNowId, srcId) || srcNowId.IsReparse)
            return "Файлы: файл или папка изменились после подтверждения; операция отменена.";
        if (!TryRevalidateSnapshot(dst, srcRootId, srcParent, srcParentId, out error)) return "Файлы: " + error;
        if (!TryEnsureMissingTarget(dstCanonical, out error)) return "Файлы: " + error;

        try
        {
            if (srcId.IsDirectory) Directory.Move(srcNow.Canonical, dstCanonical);
            else File.Move(srcNow.Canonical, dstCanonical);
            return "Файлы: переименовано: " + srcNow.Canonical + " → " + dstCanonical;
        }
        catch (Exception e) { return "Файлы: не удалось переименовать — " + e.Message; }
    }

    string DoOverwrite(string[] words)
    {
        if (words.Length != 4) return "Файлы: используйте: файлы перезаписать 1:новый.txt 1:старый.txt";
        string srcToken = words[2], dstToken = words[3];
        ResolvedPath src, dst;
        string srcParent, dstParent, error;
        ItemIdentity srcRootId, srcParentId, dstRootId, dstParentId;
        if (!TryCaptureBase(srcToken, out src, out srcParent, out srcRootId, out srcParentId, out error))
            return "Файлы: источник: " + error;
        if (!TryCaptureBase(dstToken, out dst, out dstParent, out dstRootId, out dstParentId, out error))
            return "Файлы: назначение: " + error;

        ItemIdentity srcId, dstId;
        if (!TryCaptureExistingFile(src, out srcId, out error)) return "Файлы: " + error;
        if (!TryCaptureExistingFile(dst, out dstId, out error)) return "Файлы: " + error;
        if (string.Equals(src.Canonical, dst.Canonical, StringComparison.OrdinalIgnoreCase) || ItemIdentity.SameObject(srcId, dstId))
            return "Файлы: это один и тот же файл.";

        string backup;
        if (!TryMakeUniqueSibling(dst.Canonical, ".backup-", out backup, out error)) return "Файлы: " + error;
        if (!EnsureNoReparseUnderRoot(dst.RootCanonical, backup, out error)) return "Файлы: " + error;

        if (!Ask("Перезаписать файл?\nФайл: " + dst.Canonical + "\nСодержимым: " + src.Canonical + "\nРезервная копия: " + backup))
            return "Файлы: перезапись отменена.";

        ResolvedPath srcNow, dstNow;
        if (!TryRecheckBase(srcToken, src, srcRootId, srcParent, srcParentId, out srcNow, out error)) return "Файлы: " + error;
        if (!TryRecheckBase(dstToken, dst, dstRootId, dstParent, dstParentId, out dstNow, out error)) return "Файлы: " + error;
        if (!TryRecheckExistingFile(srcNow.Canonical, srcId, out error)) return "Файлы: " + error;
        if (!TryRecheckExistingFile(dstNow.Canonical, dstId, out error)) return "Файлы: " + error;
        if (!TryEnsureMissingBackup(backup, out error)) return "Файлы: " + error;

        if (srcId.Length > LargeCopyThreshold)
        {
            StartBackground(() => RunOverwriteJob(srcNow, srcRootId, srcParentId, srcId, dstNow, dstRootId, dstParentId, dstId, backup));
            return "Файлы: перезапись запущена: " + dstNow.Canonical + " (резервная копия: " + backup + ")";
        }

        if (!OverwriteFileCore(srcNow.Canonical, dstNow.Canonical, srcId, dstId, backup, out error))
            return "Файлы: ошибка перезаписи — " + error;
        return "Файлы: перезаписано: " + dstNow.Canonical + " (резервная копия: " + backup + ")";
    }

    string DoDelete(string[] words)
    {
        if (words.Length != 3) return "Файлы: используйте: файлы удалить 1:старый.txt";
        string token = words[2];
        ResolvedPath rp;
        string parent, error;
        ItemIdentity rootId, parentId;
        if (!TryCaptureBase(token, out rp, out parent, out rootId, out parentId, out error)) return "Файлы: " + error;
        ItemIdentity fileId;
        if (!TryCaptureExistingFile(rp, out fileId, out error)) return "Файлы: " + error;

        string quarantine;
        if (!TryMakeUniqueSibling(rp.Canonical, ".quarantine-", out quarantine, out error)) return "Файлы: " + error;
        if (!EnsureNoReparseUnderRoot(rp.RootCanonical, quarantine, out error)) return "Файлы: " + error;

        if (!Ask("Удалить файл в карантин?\nФайл: " + rp.Canonical + "\nКарантин: " + quarantine))
            return "Файлы: удаление отменено.";

        ResolvedPath now;
        if (!TryRecheckBase(token, rp, rootId, parent, parentId, out now, out error)) return "Файлы: " + error;
        if (!TryRecheckExistingFile(now.Canonical, fileId, out error)) return "Файлы: " + error;
        if (!TryEnsureMissingTarget(quarantine, out error)) return "Файлы: " + error;

        try { File.Move(now.Canonical, quarantine); }
        catch (Exception e) { return "Файлы: не удалось переместить в карантин (файл на месте) — " + e.Message; }
        ItemIdentity moved;
        try { moved = CaptureIdentity(quarantine); } catch (Exception) { moved = new ItemIdentity(); }
        ItemIdentity original;
        try { original = CaptureIdentity(now.Canonical); } catch (Exception) { original = new ItemIdentity(); }
        if (!moved.Exists || !ItemIdentity.SameObject(moved, fileId) || original.Exists)
            return "Файлы: карантин не подтверждён; проверьте файл: " + quarantine;
        return "Файлы: файл в карантине: " + quarantine + " (обратимо; было: " + now.Canonical + ")";
    }

    // ---------------------------------------------------------------------
    // Background copy / overwrite (large files do not block the UI thread)

    void StartBackground(Func<string> job)
    {
        Interlocked.Exchange(ref handedOff, 1);
        try
        {
            Task.Factory.StartNew(() =>
            {
                string message;
                try { message = job(); }
                catch (Exception e) { message = "Файлы: ошибка — " + e.Message; }
                Interlocked.Exchange(ref busy, 0);
                NotifySafe(message);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch
        {
            Interlocked.Exchange(ref handedOff, 0);
            throw;
        }
    }

    void NotifySafe(string message)
    {
        try { if (notify != null && !string.IsNullOrEmpty(message)) notify(message); }
        catch (Exception) { }
    }

    string RunCopyJob(ResolvedPath src, ItemIdentity srcRootId, ItemIdentity srcParentId, ItemIdentity srcId,
        ResolvedPath dst, ItemIdentity dstRootId, ItemIdentity dstParentId)
    {
        string error;
        if (!TryRevalidateSnapshot(src, srcRootId, Path.GetDirectoryName(src.Canonical), srcParentId, out error))
            return "Файлы: копирование отменено: " + error;
        if (!TryRevalidateSnapshot(dst, dstRootId, Path.GetDirectoryName(dst.Canonical), dstParentId, out error))
            return "Файлы: копирование отменено: " + error;
        if (!TryRecheckExistingFile(src.Canonical, srcId, out error))
            return "Файлы: копирование отменено: " + error;
        if (!TryEnsureMissingTarget(dst.Canonical, out error))
            return "Файлы: копирование отменено: " + error;
        if (!CopyFileCore(src.Canonical, dst.Canonical, srcId, out error))
            return "Файлы: ошибка копирования — " + error;
        return "Файлы: скопировано: " + src.Canonical + " → " + dst.Canonical;
    }

    string RunOverwriteJob(ResolvedPath src, ItemIdentity srcRootId, ItemIdentity srcParentId, ItemIdentity srcId,
        ResolvedPath dst, ItemIdentity dstRootId, ItemIdentity dstParentId, ItemIdentity dstId, string backup)
    {
        string error;
        if (!TryRevalidateSnapshot(src, srcRootId, Path.GetDirectoryName(src.Canonical), srcParentId, out error))
            return "Файлы: перезапись отменена: " + error;
        if (!TryRevalidateSnapshot(dst, dstRootId, Path.GetDirectoryName(dst.Canonical), dstParentId, out error))
            return "Файлы: перезапись отменена: " + error;
        if (!TryRecheckExistingFile(src.Canonical, srcId, out error))
            return "Файлы: перезапись отменена: " + error;
        if (!TryRecheckExistingFile(dst.Canonical, dstId, out error))
            return "Файлы: перезапись отменена: " + error;
        if (!TryEnsureMissingBackup(backup, out error))
            return "Файлы: перезапись отменена: " + error;
        if (!OverwriteFileCore(src.Canonical, dst.Canonical, srcId, dstId, backup, out error))
            return "Файлы: ошибка перезаписи — " + error;
        return "Файлы: перезаписано: " + dst.Canonical + " (резервная копия: " + backup + ")";
    }

    // ---------------------------------------------------------------------
    // File operations

    static bool CopyFileCore(string source, string destination, ItemIdentity expectedSource, out string error)
    {
        error = "";
        FileStream input = null;
        FileStream output = null;
        ItemIdentity createdId = null;
        bool ok = false;
        DateTime sourceWriteUtc = DateTime.FromFileTimeUtc(expectedSource.LastWriteTicks);
        try
        {
            input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, COPY_BUFFER, FileOptions.SequentialScan);
            ItemIdentity openedSource = IdentityFromStream(input);
            if (!ItemIdentity.SameFileState(openedSource, expectedSource) || openedSource.IsReparse || openedSource.IsDirectory)
            {
                error = "Исходный файл изменился; копирование отменено.";
                return false;
            }
            try
            {
                output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, COPY_BUFFER, FileOptions.SequentialScan);
            }
            catch (IOException)
            {
                error = "Назначение уже существует или недоступно: " + destination;
                return false;
            }
            createdId = IdentityFromStream(output);
            if (!createdId.Exists || createdId.IsDirectory || createdId.IsReparse)
            {
                error = "Не удалось создать файл назначения: " + destination;
                return false;
            }
            var buffer = new byte[COPY_BUFFER];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0) output.Write(buffer, 0, read);
            output.Flush();
            ok = true;
        }
        catch (Exception e) { error = e.Message; }
        finally
        {
            if (output != null) { try { output.Dispose(); } catch (Exception) { } }
            if (input != null) { try { input.Dispose(); } catch (Exception) { } }
            if (ok)
            {
                try { File.SetLastWriteTimeUtc(destination, sourceWriteUtc); } catch (Exception) { }
            }
            else if (createdId != null)
            {
                TryCleanupCreated(destination, createdId);
            }
        }
        if (!ok && string.IsNullOrEmpty(error)) error = "Копирование не выполнено.";
        return ok;
    }

    /// Removes only the partial file created by this very operation; never touches a pre-existing target.
    static void TryCleanupCreated(string path, ItemIdentity createdId)
    {
        try
        {
            ItemIdentity current = CaptureIdentity(path);
            if (current.Exists && !current.IsDirectory && !current.IsReparse && ItemIdentity.SameObject(current, createdId))
                File.Delete(path);
        }
        catch (Exception) { }
    }

    /// Stages the new content in the destination folder, then swaps it in with File.Replace.
    /// The original is kept as a backup and is never truncated or deleted.
    static bool OverwriteFileCore(string source, string destination, ItemIdentity expectedSource, ItemIdentity expectedDestination, string backupPath, out string error)
    {
        error = "";
        if (expectedSource == null || expectedDestination == null || expectedSource.Links > 1 || expectedDestination.Links > 1)
        {
            error = "Жёсткие ссылки запрещены.";
            return false;
        }
        FileStream input = null;
        FileStream staged = null;
        string stagedPath = null;
        string parentPath = Path.GetDirectoryName(destination);
        ItemIdentity parentStart;
        if (!TryGetExistingDirectory(parentPath, out parentStart, out error)) return false;
        ItemIdentity stagedId = null;
        bool prepared = false;
        DateTime sourceWriteUtc = DateTime.FromFileTimeUtc(expectedSource.LastWriteTicks);
        try
        {
            input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, COPY_BUFFER, FileOptions.SequentialScan);
            ItemIdentity openedSource = IdentityFromStream(input);
            if (!ItemIdentity.SameFileState(openedSource, expectedSource) || openedSource.IsReparse || openedSource.IsDirectory || openedSource.Links > 1)
            {
                error = "Исходный файл изменился; перезапись отменена.";
                return false;
            }
            if (ItemIdentity.SameObject(openedSource, expectedDestination))
            {
                error = "Это один и тот же файл.";
                return false;
            }
            if (!TryMakeUniqueSibling(destination, ".stage-", out stagedPath, out error)) return false;
            try
            {
                staged = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, COPY_BUFFER, FileOptions.SequentialScan);
            }
            catch (Exception e)
            {
                error = "Не удалось создать временный файл (оригинал не тронут): " + e.Message;
                return false;
            }
            stagedId = IdentityFromStream(staged);
            if (!stagedId.Exists || stagedId.IsDirectory || stagedId.IsReparse || stagedId.Links > 1)
            {
                error = "Не удалось подготовить временный файл.";
                return false;
            }
            var buffer = new byte[COPY_BUFFER];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0) staged.Write(buffer, 0, read);
            staged.Flush();
            prepared = true;
        }
        catch (Exception e) { error = e.Message; }
        finally
        {
            if (staged != null) { try { staged.Dispose(); } catch (Exception) { } }
            if (input != null) { try { input.Dispose(); } catch (Exception) { } }
            if (!prepared && stagedId != null) TryCleanupCreated(stagedPath, stagedId);
        }
        if (!prepared)
        {
            if (string.IsNullOrEmpty(error)) error = "Перезапись не подготовлена.";
            return false;
        }

        try { File.SetLastWriteTimeUtc(stagedPath, sourceWriteUtc); } catch (Exception) { }
        ItemIdentity stagedNow;
        try { stagedNow = CaptureIdentity(stagedPath); }
        catch (Exception e) { error = e.Message; TryCleanupCreated(stagedPath, stagedId); return false; }
        if (!ItemIdentity.SameObject(stagedNow, stagedId) || stagedNow.IsReparse || stagedNow.IsDirectory)
        {
            error = "Временный файл изменился; перезапись отменена.";
            TryCleanupCreated(stagedPath, stagedId);
            return false;
        }
        if (!EnsureNoReparseAncestors(parentPath, out error))
        {
            TryCleanupCreated(stagedPath, stagedId);
            return false;
        }
        ItemIdentity parentNow;
        if (!TryGetExistingDirectory(parentPath, out parentNow, out error) || !ItemIdentity.SameObject(parentStart, parentNow))
        {
            error = "Папка изменилась; перезапись отменена. " + error;
            TryCleanupCreated(stagedPath, stagedId);
            return false;
        }
        if (!TryRecheckExistingFile(destination, expectedDestination, out error))
        {
            TryCleanupCreated(stagedPath, stagedId);
            return false;
        }
        if (!TryEnsureMissingBackup(backupPath, out error))
        {
            TryCleanupCreated(stagedPath, stagedId);
            return false;
        }
        try
        {
            File.Replace(stagedPath, destination, backupPath);
            return true;
        }
        catch (Exception e)
        {
            error = "Не удалось заменить файл (оригинал сохранён): " + e.Message;
            TryCleanupCreated(stagedPath, stagedId);
            return false;
        }
    }

    // ---------------------------------------------------------------------
    // Validation and identity helpers

    string ShowFolderPicker()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("выбор папки доступен только в окне приложения");
        using (var dialog = new FolderBrowserDialog())
        {
            dialog.Description = "Выберите папку для команд «файлы»";
            dialog.ShowNewFolderButton = false;
            return dialog.ShowDialog() == DialogResult.OK ? dialog.SelectedPath : null;
        }
    }

    bool Ask(string message)
    {
        try { return confirm != null && confirm(message); }
        catch (Exception) { return false; }
    }

    AccessRoot FindRoot(int id)
    {
        foreach (AccessRoot root in roots) if (root.Id == id) return root;
        return null;
    }

    AccessRoot FindRootByPath(string canonical)
    {
        foreach (AccessRoot root in roots)
            if (string.Equals(root.Path, canonical, StringComparison.OrdinalIgnoreCase)) return root;
        return null;
    }

    bool TryCaptureBase(string token, out ResolvedPath rp, out string parent, out ItemIdentity rootId, out ItemIdentity parentId, out string error)
    {
        rp = null; parent = null; rootId = null; parentId = null; error = "";
        if (!TryResolveInput(token, out rp, out error)) return false;
        if (rp.IsRoot) { error = "Нельзя изменять саму подключённую папку."; return false; }
        parent = Path.GetDirectoryName(rp.Canonical);
        if (string.IsNullOrEmpty(parent)) { error = "Не удалось определить папку для пути."; return false; }
        try { rootId = CaptureIdentity(rp.RootCanonical); }
        catch (Exception e) { error = e.Message; return false; }
        if (!rootId.Exists || !rootId.IsDirectory || rootId.IsReparse)
        {
            error = "Разрешённая папка недоступна: " + rp.RootCanonical;
            return false;
        }
        if (!TryGetExistingDirectory(parent, out parentId, out error)) return false;
        return true;
    }

    bool TryRecheckBase(string token, ResolvedPath expected, ItemIdentity expectedRootId,
        string expectedParent, ItemIdentity expectedParentId, out ResolvedPath now, out string error)
    {
        now = null; error = "";
        if (!TryResolveInput(token, out now, out error)) return false;
        if (now.IsRoot || expected.IsRoot || !string.Equals(now.Canonical, expected.Canonical, StringComparison.OrdinalIgnoreCase))
        {
            error = "Путь изменился после подтверждения; операция отменена.";
            return false;
        }
        if (!TryRevalidateSnapshot(now, expectedRootId, expectedParent, expectedParentId, out error))
        {
            error = "Путь изменился после подтверждения; операция отменена. " + error;
            return false;
        }
        return true;
    }

    static bool TryRevalidateSnapshot(ResolvedPath rp, ItemIdentity expectedRootId,
        string expectedParent, ItemIdentity expectedParentId, out string error)
    {
        error = "";
        string rootCanonical;
        if (!TryValidateRootPath(rp.Root.Path, out rootCanonical, out error)) return false;
        if (!string.Equals(rootCanonical, rp.RootCanonical, StringComparison.OrdinalIgnoreCase))
        {
            error = "разрешённая папка изменилась.";
            return false;
        }
        if (!EnsureNoReparseUnderRoot(rootCanonical, rp.Canonical, out error)) return false;
        ItemIdentity rootNow;
        try { rootNow = CaptureIdentity(rootCanonical); }
        catch (Exception e) { error = e.Message; return false; }
        if (!ItemIdentity.SameObject(rootNow, expectedRootId))
        {
            error = "разрешённая папка изменилась.";
            return false;
        }
        string parentNow = Path.GetDirectoryName(rp.Canonical);
        if (!string.Equals(parentNow, expectedParent, StringComparison.OrdinalIgnoreCase))
        {
            error = "папка изменилась.";
            return false;
        }
        ItemIdentity parentIdNow;
        if (!TryGetExistingDirectory(expectedParent, out parentIdNow, out error)) return false;
        if (!ItemIdentity.SameObject(parentIdNow, expectedParentId))
        {
            error = "папка изменилась.";
            return false;
        }
        return true;
    }

    static bool TryCaptureExistingFile(ResolvedPath rp, out ItemIdentity id, out string error)
    {
        id = null; error = "";
        try { id = CaptureIdentity(rp.Canonical); }
        catch (Exception e) { error = e.Message; return false; }
        if (!id.Exists) { error = "Файл не найден: " + rp.Canonical; return false; }
        if (id.IsReparse) { error = "Ссылки и точки монтирования запрещены: " + rp.Canonical; return false; }
        if (id.IsDirectory) { error = "Это папка, а не файл: " + rp.Canonical; return false; }
        if (id.Links > 1) { error = "Жёсткие ссылки запрещены: " + rp.Canonical; return false; }
        return true;
    }

    static bool TryCaptureDirectory(ResolvedPath rp, out ItemIdentity id, out string error)
    {
        id = null; error = "";
        try { id = CaptureIdentity(rp.Canonical); }
        catch (Exception e) { error = e.Message; return false; }
        if (!id.Exists) { error = "Папка не найдена: " + rp.Canonical; return false; }
        if (id.IsReparse) { error = "Ссылки и точки монтирования запрещены: " + rp.Canonical; return false; }
        if (!id.IsDirectory) { error = "Это не папка: " + rp.Canonical; return false; }
        return true;
    }

    static bool TryRecheckExistingFile(string canonical, ItemIdentity expected, out string error)
    {
        error = "";
        ItemIdentity now;
        try { now = CaptureIdentity(canonical); }
        catch (Exception e) { error = e.Message; return false; }
        if (!ItemIdentity.SameFileState(now, expected) || now.IsReparse || now.IsDirectory)
        {
            error = "Файл изменился после подтверждения; операция отменена: " + canonical;
            return false;
        }
        return true;
    }

    static bool TryEnsureMissingTarget(string canonical, out string error)
    {
        error = "";
        ItemIdentity id;
        try { id = CaptureIdentity(canonical); }
        catch (Exception e) { error = e.Message; return false; }
        if (id.Exists)
        {
            error = (id.IsDirectory ? "Папка уже существует: " : "Файл уже существует: ") + canonical;
            return false;
        }
        return true;
    }

    static bool TryEnsureMissingBackup(string backup, out string error)
    {
        error = "";
        ItemIdentity id;
        try { id = CaptureIdentity(backup); }
        catch (Exception e) { error = e.Message; return false; }
        if (id.Exists)
        {
            error = "Резервная копия уже существует: " + backup;
            return false;
        }
        return true;
    }

    static bool TryMakeUniqueSibling(string targetCanonical, string tag, out string sibling, out string error)
    {
        sibling = null; error = "";
        string parent = Path.GetDirectoryName(targetCanonical);
        if (string.IsNullOrEmpty(parent)) { error = "Неверный путь."; return false; }
        string name = Path.GetFileName(targetCanonical);
        int available = MaxPathLength - parent.Length - 1;
        if (available < tag.Length + 13) { error = "Слишком длинный путь."; return false; }
        for (int attempt = 0; attempt < 8; attempt++)
        {
            string token = Guid.NewGuid().ToString("N").Substring(0, 12);
            string leaf = name + tag + token;
            if (leaf.Length > available)
            {
                int maxName = available - tag.Length - token.Length;
                if (maxName < 1) { error = "Слишком длинный путь."; return false; }
                string cut = name.Length > maxName ? name.Substring(0, maxName) : name;
                leaf = cut + tag + token;
            }
            if (!ValidateLeafName(leaf, out error)) return false;
            string candidate = parent + "\\" + leaf;
            ItemIdentity id;
            try { id = CaptureIdentity(candidate); }
            catch (Exception e) { error = e.Message; return false; }
            if (!id.Exists) { sibling = candidate; return true; }
        }
        error = "Не удалось подобрать уникальное имя в папке.";
        return false;
    }

    static bool TryGetExistingDirectory(string path, out ItemIdentity id, out string error)
    {
        id = null; error = "";
        try { id = CaptureIdentity(path); }
        catch (Exception e) { error = e.Message; return false; }
        if (!id.Exists) { error = "Папка недоступна: " + path; return false; }
        if (id.IsReparse) { error = "Ссылки и точки монтирования запрещены: " + path; return false; }
        if (!id.IsDirectory) { error = "Это не папка: " + path; return false; }
        return true;
    }

    bool TryResolveInput(string token, out ResolvedPath result, out string error)
    {
        result = null; error = "";
        if (string.IsNullOrEmpty(token)) { error = "Путь не указан."; return false; }

        int colon = token.IndexOf(':');
        if (colon > 0 && AllDigits(token, 0, colon))
        {
            int id;
            if (!int.TryParse(token.Substring(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out id))
            {
                error = "Неверный номер папки.";
                return false;
            }
            AccessRoot root = FindRoot(id);
            if (root == null) { error = "Папка " + id + " не подключена."; return false; }
            string rootCanonical;
            if (!TryValidateRootPath(root.Path, out rootCanonical, out error)) return false;
            string rel = token.Substring(colon + 1);
            string normalizedRel;
            if (!ValidateRelativeSyntax(rel, out normalizedRel, out error)) return false;
            string target;
            if (normalizedRel.Length == 0) target = rootCanonical;
            else
            {
                if (rootCanonical.Length + 1 + normalizedRel.Length > MaxPathLength)
                {
                    error = "Слишком длинный путь.";
                    return false;
                }
                target = rootCanonical + "\\" + normalizedRel;
            }
            if (!IsUnderOrEqual(rootCanonical, target)) { error = "Путь вне разрешённой папки."; return false; }
            if (!EnsureNoReparseUnderRoot(rootCanonical, target, out error)) return false;
            result = new ResolvedPath { Canonical = target, Root = root, RootCanonical = rootCanonical, IsRoot = target.Length == rootCanonical.Length };
            return true;
        }

        string canonical;
        if (!TryNormalizeAbsolute(token, out canonical, out error)) return false;
        AccessRoot match = null;
        string matchRootCanonical = null;
        string matchError = null;
        foreach (AccessRoot root in roots)
        {
            if (!IsUnderOrEqual(root.Path, canonical)) continue;
            string rootCanonical;
            if (!TryValidateRootPath(root.Path, out rootCanonical, out error))
            {
                matchError = error;
                continue;
            }
            if (!IsUnderOrEqual(rootCanonical, canonical)) continue;
            match = root;
            matchRootCanonical = rootCanonical;
            break;
        }
        if (match == null)
        {
            error = matchError ?? "Путь вне разрешённых папок.";
            return false;
        }
        string targetCanonical = matchRootCanonical + canonical.Substring(matchRootCanonical.Length);
        if (!EnsureNoReparseUnderRoot(matchRootCanonical, targetCanonical, out error)) return false;
        result = new ResolvedPath
        {
            Canonical = targetCanonical,
            Root = match,
            RootCanonical = matchRootCanonical,
            IsRoot = targetCanonical.Length == matchRootCanonical.Length
        };
        return true;
    }

    static bool TryValidateRootPath(string stored, out string canonical, out string error)
    {
        canonical = null; error = "";
        if (string.IsNullOrWhiteSpace(stored)) { error = "Путь папки не задан."; return false; }
        string normalized;
        if (!TryNormalizeAbsolute(stored, out normalized, out error)) return false;
        if (normalized.Length <= 3) { error = "Нельзя подключить весь диск."; return false; }
        string driveError;
        if (!IsLocalDrive(normalized, out driveError)) { error = driveError; return false; }

        ItemIdentity id;
        try { id = CaptureIdentity(normalized); }
        catch (Exception e) { error = e.Message; return false; }
        if (!id.Exists) { error = "Папка недоступна: " + normalized; return false; }
        if (id.IsReparse) { error = "Ссылки и точки монтирования запрещены: " + normalized; return false; }
        if (!id.IsDirectory) { error = "Это не папка: " + normalized; return false; }
        if (!EnsureNoReparseAncestors(normalized, out error)) return false;
        canonical = normalized;
        return true;
    }

    static bool EnsureNoReparseAncestors(string canonical, out string error)
    {
        error = "";
        try
        {
            string current = canonical;
            while (true)
            {
                uint attrs;
                bool exists;
                if (!TryGetAttributes(current, out attrs, out exists) || !exists)
                {
                    error = "Папка недоступна: " + current;
                    return false;
                }
                if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                {
                    error = "Ссылки и точки монтирования запрещены: " + current;
                    return false;
                }
                if ((attrs & FILE_ATTRIBUTE_DIRECTORY) == 0)
                {
                    error = "Это не папка: " + current;
                    return false;
                }
                if (current.Length <= 3) break;
                string parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
                current = parent;
            }
            return true;
        }
        catch (Exception e) { error = e.Message; return false; }
    }

    static bool EnsureNoReparseUnderRoot(string rootCanonical, string target, out string error)
    {
        error = "";
        if (!IsUnderOrEqual(rootCanonical, target)) { error = "Путь вне разрешённой папки."; return false; }
        if (target.Length == rootCanonical.Length) return true;
        try
        {
            string[] parts = target.Substring(rootCanonical.Length + 1).Split('\\');
            string current = rootCanonical;
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Length == 0) { error = "Пустой элемент пути запрещён."; return false; }
                if (!ValidateLeafName(part, out error)) return false;
                current = current + "\\" + part;
                uint attrs;
                bool exists;
                if (!TryGetAttributes(current, out attrs, out exists)) return false;
                if (!exists) break;
                if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                {
                    error = "Ссылки и точки монтирования запрещены: " + current;
                    return false;
                }
                bool isDir = (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
                if (i < parts.Length - 1 && !isDir)
                {
                    error = "Не папка на пути: " + current;
                    return false;
                }
            }
            return true;
        }
        catch (Exception e) { error = e.Message; return false; }
    }

    static bool TryNormalizeAbsolute(string raw, out string canonical, out string error)
    {
        canonical = null; error = "";
        if (string.IsNullOrWhiteSpace(raw)) { error = "Пустой путь."; return false; }
        if (raw.Length > MaxPathLength) { error = "Слишком длинный путь."; return false; }
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c < 32) { error = "Управляющие символы в пути запрещены."; return false; }
        }
        raw = raw.Replace('/', '\\');
        if (raw.StartsWith("\\\\", StringComparison.Ordinal))
        {
            error = "Сетевые и служебные пути запрещены.";
            return false;
        }
        if (raw.Length < 3 || raw[1] != ':' || !IsAsciiLetter(raw[0]) || raw[2] != '\\')
        {
            error = "Укажите полный локальный путь вида C:\\...";
            return false;
        }
        if (raw.IndexOf(':', 2) >= 0)
        {
            error = "Двоеточие в пути запрещено.";
            return false;
        }
        string rest = raw.Substring(3);
        if (rest.Length > 0)
        {
            foreach (string part in rest.Split('\\'))
            {
                if (part.Length == 0) { error = "Пустой элемент пути запрещён."; return false; }
                if (!ValidateLeafName(part, out error)) return false;
            }
        }

        string full;
        try { full = Path.GetFullPath(raw); }
        catch (Exception e) { error = "Некорректный путь: " + e.Message; return false; }
        if (full.Length > MaxPathLength) { error = "Слишком длинный путь."; return false; }
        if (full.Length < 3 || full[1] != ':' || full[2] != '\\')
        {
            error = "Укажите полный локальный путь вида C:\\...";
            return false;
        }
        if (full.IndexOf(':', 2) >= 0)
        {
            error = "Двоеточие в пути запрещено.";
            return false;
        }
        string fullRest = full.Substring(3);
        if (fullRest.Length > 0)
        {
            foreach (string part in fullRest.Split('\\'))
            {
                if (part.Length == 0) { error = "Пустой элемент пути запрещён."; return false; }
                if (!ValidateLeafName(part, out error)) return false;
            }
        }
        canonical = char.ToUpperInvariant(full[0]) + full.Substring(1);
        return true;
    }

    static bool ValidateRelativeSyntax(string relative, out string normalized, out string error)
    {
        normalized = null; error = "";
        relative = relative.Replace('/', '\\');
        if (relative.Length == 0) { normalized = ""; return true; }
        if (relative[0] == '\\' || relative[relative.Length - 1] == '\\')
        {
            error = "Путь после номера папки укажите без ведущего и замыкающего \\.";
            return false;
        }
        if (relative.IndexOf(':') >= 0)
        {
            error = "Двоеточие в пути запрещено.";
            return false;
        }
        foreach (string part in relative.Split('\\'))
        {
            if (part.Length == 0) { error = "Пустой элемент пути запрещён."; return false; }
            if (!ValidateLeafName(part, out error)) return false;
        }
        normalized = relative;
        return true;
    }

    static bool ValidateLeafName(string name, out string error)
    {
        error = "";
        if (string.IsNullOrEmpty(name)) { error = "Пустое имя."; return false; }
        if (name.Length > 255) { error = "Слишком длинное имя."; return false; }
        if (name == "." || name == "..")
        {
            error = "Переходы . и .. запрещены.";
            return false;
        }
        if (name[name.Length - 1] == ' ' || name[name.Length - 1] == '.')
        {
            error = "Имя не может заканчиваться пробелом или точкой.";
            return false;
        }
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c == '*' || c == '?') { error = "Маски * и ? запрещены."; return false; }
            if (c == ':') { error = "Двоеточие в пути запрещено."; return false; }
            if (c == '/' || c == '\\') { error = "Разделители пути в имени запрещены."; return false; }
            if (c < 32 || c == '<' || c == '>' || c == '"' || c == '|')
            {
                error = "Недопустимый символ в имени.";
                return false;
            }
        }
        string stem = name;
        int dot = stem.IndexOf('.');
        if (dot >= 0) stem = stem.Substring(0, dot);
        stem = stem.TrimEnd(' ').ToUpperInvariant();
        if (IsReservedDeviceName(stem))
        {
            error = "Зарезервированное имя Windows запрещено.";
            return false;
        }
        return true;
    }

    static bool ValidateSearchQuery(string query, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(query)) { error = "Пустой запрос поиска."; return false; }
        if (query.Length > 100) { error = "Слишком длинный запрос поиска."; return false; }
        foreach (char c in query)
        {
            if (c < 32 || c == '*' || c == '?' || c == ':' || c == '\\' || c == '/' || c == '"' || c == '<' || c == '>' || c == '|')
            {
                error = "В запросе поиска запрещены маски, пути и служебные символы.";
                return false;
            }
        }
        return true;
    }

    static bool IsReservedDeviceName(string stem)
    {
        if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" ||
            stem == "CONIN$" || stem == "CONOUT$" || stem == "CLOCK$") return true;
        if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)))
        {
            char digit = stem[3];
            if (digit >= '1' && digit <= '9') return true;
        }
        return false;
    }

    static bool IsLocalDrive(string canonical, out string error)
    {
        error = "";
        try
        {
            string root = Path.GetPathRoot(canonical);
            if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
            {
                error = "Только локальные диски.";
                return false;
            }
            var drive = new DriveInfo(root);
            if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable)
            {
                error = "Только локальные диски.";
                return false;
            }
            return true;
        }
        catch (Exception e) { error = "Диск недоступен: " + e.Message; return false; }
    }

    static bool IsUnderOrEqual(string root, string path)
    {
        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(path)) return false;
        if (string.Equals(root, path, StringComparison.OrdinalIgnoreCase)) return true;
        return path.Length > root.Length &&
               path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
               path[root.Length] == '\\';
    }

    static bool AllDigits(string text, int start, int end)
    {
        if (end <= start) return false;
        for (int i = start; i < end; i++) if (text[i] < '0' || text[i] > '9') return false;
        return true;
    }

    static bool IsAsciiLetter(char c)
    {
        return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
    }

    static string NormalizeCommand(string word)
    {
        if (word == null) return "";
        return word.Trim().TrimEnd(':', ',', '.', '!').ToLowerInvariant();
    }

    static string[] SplitTokens(string text, out string error)
    {
        error = null;
        var list = new List<string>();
        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length) break;
            if (text[i] == '"')
            {
                i++;
                int start = i;
                while (i < text.Length && text[i] != '"') i++;
                if (i >= text.Length) { error = "незакрытая кавычка."; break; }
                list.Add(text.Substring(start, i - start));
                i++;
                if (i < text.Length && !char.IsWhiteSpace(text[i]))
                {
                    error = "после кавычки нужен пробел.";
                    break;
                }
            }
            else
            {
                int start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
                list.Add(text.Substring(start, i - start));
            }
        }
        return list.ToArray();
    }

    static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " Б";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " КБ";
        if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " МБ";
        return (bytes / (1024.0 * 1024 * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " ГБ";
    }

    void LoadState()
    {
        roots.Clear();
        nextRootId = 1;
        try
        {
            if (!File.Exists(statePath)) return;
            string text = File.ReadAllText(statePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) return;
            var json = new JavaScriptSerializer();
            var data = json.Deserialize<Dictionary<string, object>>(text);
            if (data == null) return;
            object rawNext;
            int storedNext;
            if (data.TryGetValue("nextId", out rawNext) && TryInt(rawNext, out storedNext) && storedNext > 0)
                nextRootId = storedNext;
            object rawRoots;
            var usedIds = new HashSet<int>();
            var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (data.TryGetValue("roots", out rawRoots) && rawRoots != null && !(rawRoots is string))
            {
                var list = rawRoots as System.Collections.IEnumerable;
                if (list != null)
                {
                    foreach (object item in list)
                    {
                        var d = item as Dictionary<string, object>;
                        if (d == null) continue;
                        object idRaw, pathRaw;
                        if (!d.TryGetValue("id", out idRaw) || !d.TryGetValue("path", out pathRaw)) continue;
                        int id;
                        string path = pathRaw as string;
                        if (!TryInt(idRaw, out id) || id <= 0 || string.IsNullOrWhiteSpace(path)) continue;
                        if (!usedIds.Add(id) || !usedPaths.Add(path)) continue;
                        roots.Add(new AccessRoot { Id = id, Path = path });
                        if (id >= nextRootId) nextRootId = id + 1;
                    }
                }
            }
        }
        catch (Exception)
        {
            roots.Clear();
            nextRootId = 1;
        }
    }

    static bool TryInt(object raw, out int value)
    {
        value = 0;
        if (raw == null) return false;
        try
        {
            value = Convert.ToInt32(raw, CultureInfo.InvariantCulture);
            return true;
        }
        catch (Exception) { return false; }
    }

    void SaveState()
    {
        var entries = new List<Dictionary<string, object>>();
        foreach (AccessRoot root in roots)
            entries.Add(new Dictionary<string, object> { { "id", root.Id }, { "path", root.Path } });
        var data = new Dictionary<string, object>
        {
            { "version", 1 },
            { "nextId", nextRootId },
            { "roots", entries.ToArray() }
        };
        string json = new JavaScriptSerializer().Serialize(data);
        File.WriteAllText(statePath, json, new UTF8Encoding(false));
    }

    // ---------------------------------------------------------------------
    // Native helpers (metadata identity and Recycle Bin)

    static ItemIdentity CaptureIdentity(string path)
    {
        IntPtr handle = CreateFileW(path, 0, FILE_SHARE_READ_WRITE_DELETE, IntPtr.Zero, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
        if (handle == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            if (err == 2 || err == 3) return new ItemIdentity();
            throw new IOException("Не удалось проверить путь (код " + err + "): " + path);
        }
        try
        {
            BY_HANDLE_FILE_INFORMATION info;
            if (!GetFileInformationByHandle(handle, out info))
                throw new IOException("Не удалось получить сведения о пути (код " + Marshal.GetLastWin32Error() + "): " + path);
            return IdentityFromInfo(info);
        }
        finally { CloseHandle(handle); }
    }

    static ItemIdentity IdentityFromStream(FileStream stream)
    {
        BY_HANDLE_FILE_INFORMATION info;
        if (!GetFileInformationByHandle(stream.SafeFileHandle.DangerousGetHandle(), out info))
            throw new IOException("Не удалось получить сведения о файле (код " + Marshal.GetLastWin32Error() + ").");
        return IdentityFromInfo(info);
    }

    static ItemIdentity IdentityFromInfo(BY_HANDLE_FILE_INFORMATION info)
    {
        return new ItemIdentity
        {
            Exists = true,
            IsDirectory = (info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0,
            IsReparse = (info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0,
            Volume = info.VolumeSerialNumber,
            Index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow,
            Length = ((long)info.FileSizeHigh << 32) | info.FileSizeLow,
            LastWriteTicks = ((long)info.LastWriteTime.dwHighDateTime << 32) | info.LastWriteTime.dwLowDateTime,
            Links = info.NumberOfLinks
        };
    }

    static bool TryGetAttributes(string path, out uint attrs, out bool exists)
    {
        attrs = GetFileAttributesW(path);
        if (attrs == INVALID_FILE_ATTRIBUTES)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == 2 || err == 3) { attrs = 0; exists = false; return true; }
            throw new IOException("Не удалось проверить путь (код " + err + "): " + path);
        }
        exists = true;
        return true;
    }

    sealed class AccessRoot
    {
        public int Id;
        public string Path;
    }

    sealed class ResolvedPath
    {
        public string Canonical;
        public AccessRoot Root;
        public string RootCanonical;
        public bool IsRoot;
    }

    sealed class SearchDir
    {
        public string Path;
        public int Depth;
    }

    sealed class ItemIdentity
    {
        public bool Exists;
        public bool IsDirectory;
        public bool IsReparse;
        public uint Volume;
        public ulong Index;
        public long Length;
        public long LastWriteTicks;
        public uint Links;

        public static bool SameObject(ItemIdentity a, ItemIdentity b)
        {
            if (a == null || b == null) return false;
            if (a.Exists != b.Exists) return false;
            if (!a.Exists) return true;
            return a.IsDirectory == b.IsDirectory && a.IsReparse == b.IsReparse &&
                   a.Volume == b.Volume && a.Index == b.Index;
        }

        public static bool SameFileState(ItemIdentity a, ItemIdentity b)
        {
            if (!SameObject(a, b)) return false;
            if (!a.Exists) return true;
            if (a.IsDirectory) return true;
            return a.Length == b.Length && a.LastWriteTicks == b.LastWriteTicks && a.Links == b.Links;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(IntPtr hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFileAttributesW")]
    static extern uint GetFileAttributesW(string lpFileName);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);
}
