using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

/// Focused checks for SafeFiles. Every fixture lives under one temporary folder owned by the test.
static class SafeFilesTests
{
    public static bool Run(out string note)
    {
        var failures = new List<string>();
        int passed = 0, total = 0;
        void Check(string name, bool ok)
        {
            total++;
            if (ok) passed++; else failures.Add(name);
        }

        string baseDir = Path.Combine(Path.GetTempPath(), "CatCursor-SafeFilesTest-" + Guid.NewGuid().ToString("N"));
        string assistant = Path.Combine(baseDir, "assistant");
        string root1 = Path.Combine(baseDir, "root1");
        string root2 = Path.Combine(baseDir, "root2");
        string outside = Path.Combine(baseDir, "outside");
        string junction = Path.Combine(root1, "link");
        bool junctionCreated = false;
        try
        {
            Directory.CreateDirectory(assistant);
            Directory.CreateDirectory(root1);
            Directory.CreateDirectory(root2);
            Directory.CreateDirectory(outside);
            Directory.CreateDirectory(Path.Combine(root1, "sub"));

            File.WriteAllText(Path.Combine(root1, "alpha.txt"), "alpha", Encoding.UTF8);
            File.WriteAllText(Path.Combine(root1, "sub", "beta.txt"), "beta", Encoding.UTF8);
            File.WriteAllText(Path.Combine(root1, "space name.txt"), "space", Encoding.UTF8);
            File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret", Encoding.UTF8);

            int junctionError;
            junctionCreated = TryCreateJunction(junction, outside, out junctionError);
            Check("junction fixture created", junctionCreated);

            var confirms = new List<string>();
            var notes = new List<string>();
            bool confirmAnswer = true;
            Action confirmAction = null;
            var notesEvent = new ManualResetEvent(false);
            Func<string, bool> confirm = message =>
            {
                confirms.Add(message);
                if (confirmAction != null) confirmAction();
                return confirmAnswer;
            };
            Action<string> notify = message =>
            {
                lock (notes) notes.Add(message);
                notesEvent.Set();
            };

            var files = new SafeFiles(assistant, notify, confirm);
            files.PickFolder = () => root1;

            Check("null query is unrelated", files.Handle(null) == null);
            Check("empty query is unrelated", files.Handle("") == null && files.Handle("   ") == null);
            Check("ordinary phrase is unrelated", files.Handle("привет") == null);
            Check("word starting with файлы is unrelated", files.Handle("файлышка") == null);
            Check("bare prefix shows help", files.Handle("файлы") == SafeFiles.Help);
            Check("help is case insensitive and multiline", files.Handle("  ФАЙЛЫ  ") == SafeFiles.Help && SafeFiles.Help.Contains("\n"));
            Check("help command shows help", files.Handle("файлы справка") == SafeFiles.Help);
            Check("help has exact examples", SafeFiles.Help.Contains("файлы добавить") && SafeFiles.Help.Contains("файлы удалить 1:старый.txt") && SafeFiles.Help.Contains("карантин"));
            Check("unknown subcommand is handled without action", files.Handle("файлы неизвестно") != null && files.Handle("файлы неизвестно").Contains("неизвестная"));

            // Opt-in through the folder picker seam.
            confirms.Clear();
            string r = files.Handle("файлы добавить");
            Check("add root succeeds", r != null && r.Contains(Path.GetFullPath(root1)) && r.Contains("[1]"));
            Check("add root confirms exact path", confirms.Count == 1 && confirms[0].Contains(Path.GetFullPath(root1)));
            Check("state file is the only write in data folder", Directory.GetFileSystemEntries(assistant).Length == 1 && File.Exists(Path.Combine(assistant, "safe-files.json")));

            confirms.Clear();
            r = files.Handle("файлы добавить");
            Check("duplicate root is not added or confirmed", r != null && r.Contains("уже подключена") && confirms.Count == 0);

            files.PickFolder = () => root2;
            r = files.Handle("файлы добавить");
            Check("second root is added", r != null && r.Contains(Path.GetFullPath(root2)) && r.Contains("[2]"));

            r = files.Handle("файлы папки");
            Check("root list shows both roots", r != null && r.Contains(Path.GetFullPath(root1)) && r.Contains(Path.GetFullPath(root2)));

            var reloaded = new SafeFiles(assistant, notify, confirm);
            r = reloaded.Handle("файлы папки");
            Check("roots persist across restart", r != null && r.Contains(Path.GetFullPath(root1)) && r.Contains(Path.GetFullPath(root2)));

            files.PickFolder = () => null;
            confirms.Clear();
            r = files.Handle("файлы добавить");
            Check("picker cancel adds nothing", r != null && r.Contains("отменён") && confirms.Count == 0);

            files.PickFolder = () => "\\\\server\\share";
            Check("UNC root rejected", files.Handle("файлы добавить").Contains("запрещены"));
            files.PickFolder = () => Path.Combine(root1, "..", "outside");
            Check("traversal root rejected", files.Handle("файлы добавить").Contains("запрещены"));
            if (junctionCreated)
            {
                files.PickFolder = () => junction;
                Check("reparse root rejected", files.Handle("файлы добавить").Contains("Ссылки"));
            }

            // List and search stay inside the chosen roots and skip links.
            r = files.Handle("файлы список 1:");
            Check("list root shows files and folders", r != null && r.Contains("alpha.txt") && r.Contains("[папка] sub") && r.Contains("space name.txt"));
            Check("list root skips junction target", !r.Contains("secret.txt"));
            r = files.Handle("файлы список 1:sub");
            Check("list subfolder works", r != null && r.Contains("beta.txt"));
            r = files.Handle("файлы список \"" + root1 + "\"");
            Check("list by absolute path works", r != null && r.Contains("alpha.txt"));
            Check("list outside root rejected", files.Handle("файлы список \"" + outside + "\"").Contains("вне разрешённых"));
            Check("list traversal rejected", files.Handle("файлы список 1:..\\outside").Contains("..") || files.Handle("файлы список 1:..\\outside").Contains("запрещ"));
            Check("list wildcard rejected", files.Handle("файлы список 1:*").Contains("запрещ"));
            Check("list ADS rejected", files.Handle("файлы список 1:alpha.txt:evil").Contains("Двоеточие"));
            if (junctionCreated)
            {
                r = files.Handle("файлы список 1:link");
                Check("list through junction rejected", r != null && r.Contains("Ссылки"));
            }

            r = files.Handle("файлы поиск 1: beta");
            Check("search finds nested file", r != null && r.Contains("beta.txt"));
            r = files.Handle("файлы поиск 1: secret");
            Check("search does not traverse junction", r != null && !r.Contains("secret.txt"));
            Check("search wildcard rejected", files.Handle("файлы поиск 1: *").Contains("запрещ"));
            Check("search missing query rejected", files.Handle("файлы поиск 1:").Contains("используйте"));
            if (junctionCreated)
            {
                Check("search through junction rejected", files.Handle("файлы поиск 1:link secret").Contains("Ссылки"));
            }

            // mkdir
            confirmAnswer = false;
            confirms.Clear();
            r = files.Handle("файлы создать 1:newdir");
            Check("mkdir cancel does not create", r != null && r.Contains("отменено") && !Directory.Exists(Path.Combine(root1, "newdir")) && confirms.Count == 1);
            confirmAnswer = true;
            r = files.Handle("файлы создать 1:newdir");
            Check("mkdir creates folder", r != null && r.Contains("создана") && Directory.Exists(Path.Combine(root1, "newdir")));
            Check("mkdir confirms canonical path", confirms[confirms.Count - 1].Contains(Path.Combine(Path.GetFullPath(root1), "newdir")));
            Check("mkdir existing refused", files.Handle("файлы создать 1:newdir").Contains("уже существует"));
            Check("mkdir root refused", files.Handle("файлы создать 1:").Contains("саму подключённую папку"));
            Check("mkdir traversal refused", files.Handle("файлы создать 1:..\\escape").Contains("..") || files.Handle("файлы создать 1:..\\escape").Contains("запрещ"));
            Check("mkdir missing parent refused", files.Handle("файлы создать 1:missing\\nested").Contains("недоступна"));
            r = files.Handle("файлы создать 1:sub\\nested");
            Check("mkdir nested in existing folder works", r != null && Directory.Exists(Path.Combine(root1, "sub", "nested")));

            // copy
            confirmAnswer = false;
            r = files.Handle("файлы копировать 1:alpha.txt 1:alpha-copy.txt");
            Check("copy cancel leaves no target", r != null && r.Contains("отменено") && !File.Exists(Path.Combine(root1, "alpha-copy.txt")));
            confirmAnswer = true;
            r = files.Handle("файлы копировать 1:alpha.txt 1:alpha-copy.txt");
            Check("copy creates file with content", r != null && r.Contains("скопировано") && File.ReadAllText(Path.Combine(root1, "alpha-copy.txt")) == "alpha" && File.Exists(Path.Combine(root1, "alpha.txt")));
            Check("copy confirms both canonical paths", confirms[confirms.Count - 1].Contains(Path.Combine(Path.GetFullPath(root1), "alpha.txt")) && confirms[confirms.Count - 1].Contains(Path.Combine(Path.GetFullPath(root1), "alpha-copy.txt")));
            Check("copy to existing target refused", files.Handle("файлы копировать 1:alpha.txt 1:alpha-copy.txt").Contains("уже существует"));
            Check("copy directory source refused", files.Handle("файлы копировать 1:sub 1:subcopy").Contains("папка, а не файл"));
            Check("copy missing source refused", files.Handle("файлы копировать 1:missing.txt 1:other.txt").Contains("не найден"));
            Check("copy outside source refused", files.Handle("файлы копировать \"" + Path.Combine(outside, "secret.txt") + "\" 1:secret.txt").Contains("вне разрешённых"));
            Check("copy wildcard refused", files.Handle("файлы копировать 1:*.txt 1:other.txt").Contains("запрещ"));
            Check("copy same path refused", files.Handle("файлы копировать 1:alpha.txt 1:alpha.txt").Contains("совпадают"));
            Check("copy to missing parent refused", files.Handle("файлы копировать 1:alpha.txt 1:missing\\x.txt").Contains("недоступна"));
            if (junctionCreated)
            {
                r = files.Handle("файлы копировать 1:alpha.txt 1:link\\evil.txt");
                Check("copy through junction refused", r != null && r.Contains("Ссылки") && !File.Exists(Path.Combine(outside, "evil.txt")));
            }
            r = files.Handle("файлы копировать 1:alpha.txt 2:alpha2.txt");
            Check("copy across roots works", r != null && r.Contains("скопировано") && File.Exists(Path.Combine(root2, "alpha2.txt")));
            r = files.Handle("файлы копировать \"1:space name.txt\" \"1:space copy.txt\"");
            Check("quoted paths with spaces work", r != null && File.Exists(Path.Combine(root1, "space copy.txt")));
            r = files.Handle("файлы копировать \"" + Path.Combine(root1, "space name.txt") + "\" \"1:space abs copy.txt\"");
            Check("quoted absolute path with space works", r != null && File.Exists(Path.Combine(root1, "space abs copy.txt")));

            // move
            r = files.Handle("файлы перенести 1:alpha-copy.txt 1:alpha-moved.txt");
            Check("move renames file", r != null && r.Contains("перенесено") && !File.Exists(Path.Combine(root1, "alpha-copy.txt")) && File.Exists(Path.Combine(root1, "alpha-moved.txt")));
            Check("move to existing target refused", files.Handle("файлы перенести 1:alpha-moved.txt 1:alpha.txt").Contains("уже существует"));
            confirms.Clear();
            confirmAnswer = false;
            r = files.Handle("файлы перенести 1:alpha-moved.txt 1:alpha-cancel.txt");
            Check("move cancel leaves source", r != null && r.Contains("отменён") && File.Exists(Path.Combine(root1, "alpha-moved.txt")) && !File.Exists(Path.Combine(root1, "alpha-cancel.txt")));
            confirmAnswer = true;
            string moveSrc = Path.Combine(root1, "move-change.txt");
            File.WriteAllText(moveSrc, "stable", Encoding.UTF8);
            confirmAction = () => File.AppendAllText(moveSrc, "!");
            r = files.Handle("файлы перенести 1:move-change.txt 1:move-changed-dst.txt");
            confirmAction = null;
            Check("move rejects source changed during confirm", r != null && (r.Contains("изменился") || r.Contains("отменена")) && File.Exists(moveSrc) && !File.Exists(Path.Combine(root1, "move-changed-dst.txt")));

            // rename
            r = files.Handle("файлы переименовать 1:alpha-moved.txt alpha-renamed.txt");
            Check("rename file works", r != null && r.Contains("переименовано") && File.Exists(Path.Combine(root1, "alpha-renamed.txt")) && !File.Exists(Path.Combine(root1, "alpha-moved.txt")));
            Check("rename existing target refused", files.Handle("файлы переименовать 1:alpha-renamed.txt alpha.txt").Contains("уже существует"));
            int beforeConfirms = confirms.Count;
            Check("rename invalid traversal name refused", files.Handle("файлы переименовать 1:alpha-renamed.txt ..\\evil.txt").Contains("запрещ"));
            Check("rename wildcard refused", files.Handle("файлы переименовать 1:alpha-renamed.txt *.txt").Contains("запрещ"));
            Check("rename reserved name refused", files.Handle("файлы переименовать 1:alpha-renamed.txt CON").Contains("Зарезервированное"));
            Check("rename ADS name refused", files.Handle("файлы переименовать 1:alpha-renamed.txt name:stream").Contains("запрещ"));
            Check("invalid rename names never confirm", confirms.Count == beforeConfirms);
            r = files.Handle("файлы переименовать 1:newdir dir-renamed");
            Check("rename directory works", r != null && Directory.Exists(Path.Combine(root1, "dir-renamed")) && !Directory.Exists(Path.Combine(root1, "newdir")));
            string renameSrc = Path.Combine(root1, "rename-change.txt");
            File.WriteAllText(renameSrc, "stable", Encoding.UTF8);
            confirmAction = () => File.AppendAllText(renameSrc, "!");
            r = files.Handle("файлы переименовать 1:rename-change.txt rename-changed.txt");
            confirmAction = null;
            Check("rename rejects source changed during confirm", r != null && (r.Contains("изменились") || r.Contains("отменена")) && File.Exists(renameSrc) && !File.Exists(Path.Combine(root1, "rename-changed.txt")));
            Check("rename root refused", files.Handle("файлы переименовать 1: newname").Contains("саму подключённую папку"));

            // overwrite
            string owSrc = Path.Combine(root1, "ow-src.txt");
            string owDst = Path.Combine(root1, "ow-dst.txt");
            File.WriteAllText(owSrc, "new content", Encoding.UTF8);
            File.WriteAllText(owDst, "old content", Encoding.UTF8);
            confirmAnswer = false;
            confirms.Clear();
            r = files.Handle("файлы перезаписать 1:ow-src.txt 1:ow-dst.txt");
            string cancelBackup = confirms.Count > 0 ? LineStarting(confirms[confirms.Count - 1], "Резервная копия: ") : null;
            Check("overwrite cancel keeps destination", r != null && r.Contains("отменена") && File.ReadAllText(owDst) == "old content" && cancelBackup != null && !File.Exists(cancelBackup));
            confirmAnswer = true;
            confirms.Clear();
            r = files.Handle("файлы перезаписать 1:ow-src.txt 1:ow-dst.txt");
            string backup = confirms.Count > 0 ? LineStarting(confirms[confirms.Count - 1], "Резервная копия: ") : null;
            Check("overwrite replaces destination and keeps backup", r != null && r.Contains("перезаписано") && File.ReadAllText(owDst) == "new content" && File.ReadAllText(owSrc) == "new content" && backup != null && File.Exists(backup) && File.ReadAllText(backup) == "old content" && r.Contains(backup));
            Check("overwrite confirms exact paths and backup", confirms.Count > 0 && confirms[confirms.Count - 1].Contains(Path.GetFullPath(owSrc)) && confirms[confirms.Count - 1].Contains(Path.GetFullPath(owDst)) && backup != null && backup.StartsWith(Path.GetFullPath(root1) + "\\", StringComparison.OrdinalIgnoreCase));
            Check("overwrite same file refused", files.Handle("файлы перезаписать 1:ow-src.txt 1:ow-src.txt").Contains("один и тот же"));
            Check("overwrite missing destination refused", files.Handle("файлы перезаписать 1:ow-src.txt 1:missing-ow.txt").Contains("не найден"));
            Check("overwrite directory destination refused", files.Handle("файлы перезаписать 1:ow-src.txt 1:sub").Contains("папка, а не файл"));
            File.WriteAllText(owDst, "stable", Encoding.UTF8);
            confirmAction = () => File.AppendAllText(owDst, "!");
            r = files.Handle("файлы перезаписать 1:ow-src.txt 1:ow-dst.txt");
            confirmAction = null;
            Check("overwrite rejects destination changed during confirm", r != null && (r.Contains("изменился") || r.Contains("отменена")) && File.ReadAllText(owDst) == "stable!" && File.ReadAllText(owSrc) == "new content");
            File.WriteAllText(owDst, "stable", Encoding.UTF8);
            confirmAction = () => File.AppendAllText(owSrc, "!");
            r = files.Handle("файлы перезаписать 1:ow-src.txt 1:ow-dst.txt");
            confirmAction = null;
            Check("overwrite rejects source changed during confirm", r != null && (r.Contains("изменился") || r.Contains("отменена")) && File.ReadAllText(owDst) == "stable");

            // Hardlinks are rejected; File.Replace failure keeps the original intact.
            bool hardlinkCreated = CreateHardLinkW(Path.Combine(root1, "hardlink.txt"), Path.Combine(root1, "alpha.txt"), IntPtr.Zero);
            Check("hardlink fixture created", hardlinkCreated);
            if (hardlinkCreated)
            {
                Check("delete hardlink refused", files.Handle("файлы удалить 1:hardlink.txt").Contains("Жёсткие") && File.Exists(Path.Combine(root1, "hardlink.txt")) && File.Exists(Path.Combine(root1, "alpha.txt")));
                Check("copy hardlink source refused", files.Handle("файлы копировать 1:hardlink.txt 1:hardlink-copy.txt").Contains("Жёсткие") && !File.Exists(Path.Combine(root1, "hardlink-copy.txt")));
                Check("overwrite hardlink source refused", files.Handle("файлы перезаписать 1:hardlink.txt 1:ow-dst.txt").Contains("Жёсткие") && File.ReadAllText(Path.Combine(root1, "alpha.txt")) == "alpha");
                Check("overwrite hardlink destination refused", files.Handle("файлы перезаписать 1:ow-src.txt 1:hardlink.txt").Contains("Жёсткие") && File.ReadAllText(Path.Combine(root1, "alpha.txt")) == "alpha");
            }
            string lockSrc = Path.Combine(root1, "lock-src.txt");
            string lockDst = Path.Combine(root1, "lock-dst.txt");
            File.WriteAllText(lockSrc, "incoming", Encoding.UTF8);
            File.WriteAllText(lockDst, "original", Encoding.UTF8);
            confirms.Clear();
            string lockResult;
            string lockBackup = null;
            using (var hold = new FileStream(lockDst, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                lockResult = files.Handle("файлы перезаписать 1:lock-src.txt 1:lock-dst.txt");
                if (confirms.Count > 0) lockBackup = LineStarting(confirms[confirms.Count - 1], "Резервная копия: ");
            }
            Check("overwrite failure keeps original intact", lockResult != null && lockResult.Contains("ошибка перезаписи") && File.ReadAllText(lockDst) == "original" && lockBackup != null && !File.Exists(lockBackup));
            Check("overwrite failure cleans staged file", Directory.GetFiles(root1, "lock-dst.txt.stage-*").Length == 0);

            // delete (Recycle Bin only, never directories)
            string delCancel = Path.Combine(root1, "del-cancel.txt");
            File.WriteAllText(delCancel, "keep", Encoding.UTF8);
            confirmAnswer = false;
            r = files.Handle("файлы удалить 1:del-cancel.txt");
            Check("delete cancel keeps file", r != null && r.Contains("отменено") && File.Exists(delCancel));
            confirmAnswer = true;
            confirms.Clear();
            r = files.Handle("файлы удалить 1:sub");
            Check("delete directory refused", r != null && r.Contains("папка, а не файл") && Directory.Exists(Path.Combine(root1, "sub")) && confirms.Count == 0);
            r = files.Handle("файлы удалить 1:");
            Check("delete root refused", r != null && r.Contains("саму подключённую папку") && confirms.Count == 0);
            r = files.Handle("файлы удалить \"" + Path.Combine(outside, "secret.txt") + "\"");
            Check("delete outside root refused", r != null && r.Contains("вне разрешённых") && File.Exists(Path.Combine(outside, "secret.txt")) && confirms.Count == 0);
            if (junctionCreated)
            {
                r = files.Handle("файлы удалить 1:link\\secret.txt");
                Check("delete through junction refused", r != null && r.Contains("Ссылки") && File.Exists(Path.Combine(outside, "secret.txt")) && confirms.Count == 0);
            }
            Check("delete wildcard refused", files.Handle("файлы удалить 1:*.txt").Contains("запрещ") && confirms.Count == 0);
            Check("delete ADS refused", files.Handle("файлы удалить 1:del-cancel.txt:evil").Contains("Двоеточие") && confirms.Count == 0);
            string delChange = Path.Combine(root1, "del-change.txt");
            File.WriteAllText(delChange, "stable", Encoding.UTF8);
            confirmAction = () => File.AppendAllText(delChange, "!");
            r = files.Handle("файлы удалить 1:del-change.txt");
            confirmAction = null;
            Check("delete rejects file changed during confirm", r != null && (r.Contains("изменился") || r.Contains("отменена")) && File.Exists(delChange));
            string delQuarantine = Path.Combine(root1, "del-quarantine.txt");
            File.WriteAllText(delQuarantine, "quarantine", Encoding.UTF8);
            confirms.Clear();
            r = files.Handle("файлы удалить 1:del-quarantine.txt");
            string quarantinePath = confirms.Count > 0 ? LineStarting(confirms[confirms.Count - 1], "Карантин: ") : null;
            Check("delete quarantine path is shown in consent", confirms.Count > 0 && confirms[confirms.Count - 1].Contains(Path.GetFullPath(delQuarantine)) && quarantinePath != null && quarantinePath.StartsWith(Path.GetFullPath(root1) + "\\", StringComparison.OrdinalIgnoreCase));
            Check("delete quarantines owned file reversibly", r != null && r.Contains("карантин") && !File.Exists(delQuarantine) && quarantinePath != null && File.Exists(quarantinePath) && File.ReadAllText(quarantinePath) == "quarantine" && r.Contains(quarantinePath));

            // reentrancy while confirm is open
            string reentrant = null;
            confirmAction = () =>
            {
                reentrant = files.Handle("файлы папки");
                files.Tick(DateTime.Now, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                files.Tick(DateTime.Now, null);
            };
            confirmAnswer = false;
            r = files.Handle("файлы создать 1:reentrant-dir");
            confirmAction = null;
            Check("reentrant command is refused while busy", reentrant != null && reentrant.Contains("выполняется") && !Directory.Exists(Path.Combine(root1, "reentrant-dir")));

            // Background copy/overwrite path for large files.
            confirmAnswer = true;
            string bgSrc = Path.Combine(root1, "bg-src.txt");
            File.WriteAllText(bgSrc, "background", Encoding.UTF8);
            long oldThreshold = files.LargeCopyThreshold;
            files.LargeCopyThreshold = 1;
            try
            {
                notesEvent.Reset();
                lock (notes) notes.Clear();
                r = files.Handle("файлы копировать 1:bg-src.txt 1:bg-dst.txt");
                bool noticed = notesEvent.WaitOne(5000);
                string note1;
                lock (notes) note1 = notes.Count > 0 ? notes[notes.Count - 1] : null;
                Check("large copy runs in background and notifies", r != null && r.Contains("запущено") && noticed && note1 != null && note1.Contains("скопировано") && File.Exists(Path.Combine(root1, "bg-dst.txt")) && File.ReadAllText(Path.Combine(root1, "bg-dst.txt")) == "background");

                notesEvent.Reset();
                lock (notes) notes.Clear();
                File.WriteAllText(bgSrc, "updated", Encoding.UTF8);
                notesEvent.Reset();
                lock (notes) notes.Clear();
                r = files.Handle("файлы перезаписать 1:bg-src.txt 1:bg-dst.txt");
                bool noticed2 = notesEvent.WaitOne(5000);
                string note2;
                lock (notes) note2 = notes.Count > 0 ? notes[notes.Count - 1] : null;
                string bgBackup = null;
                if (note2 != null)
                {
                    int open = note2.IndexOf("(резервная копия: ", StringComparison.Ordinal);
                    int close = note2.LastIndexOf(')');
                    if (open >= 0 && close > open + 20) bgBackup = note2.Substring(open + "(резервная копия: ".Length, close - open - "(резервная копия: ".Length);
                }
                Check("large overwrite runs in background and notifies", r != null && r.Contains("запущена") && noticed2 && note2 != null && note2.Contains("перезаписано") && File.ReadAllText(Path.Combine(root1, "bg-dst.txt")) == "updated" && bgBackup != null && File.Exists(bgBackup) && File.ReadAllText(bgBackup) == "background");
                Check("background completion releases busy flag", files.Handle("файлы папки").Contains(Path.GetFullPath(root1)));
            }
            finally { files.LargeCopyThreshold = oldThreshold; }

            // revoke
            confirmAnswer = false;
            confirms.Clear();
            r = files.Handle("файлы отключить 2");
            Check("revoke cancel keeps root", r != null && r.Contains("отменён") && files.Handle("файлы папки").Contains(Path.GetFullPath(root2)));
            confirmAnswer = true;
            r = files.Handle("файлы отключить 2");
            Check("revoke removes root", r != null && r.Contains("отозван") && !files.Handle("файлы папки").Contains(Path.GetFullPath(root2)));
            Check("revoked root cannot be used by number", files.Handle("файлы список 2:").Contains("не подключена"));
            Check("revoked root cannot be used by path", files.Handle("файлы список \"" + root2 + "\"").Contains("вне разрешённых"));
            Check("revoke missing root refused", files.Handle("файлы отключить 9").Contains("не подключена"));
            var afterRevoke = new SafeFiles(assistant, notify, confirm);
            r = afterRevoke.Handle("файлы папки");
            Check("revoke persists across restart", r != null && r.Contains(Path.GetFullPath(root1)) && !r.Contains(Path.GetFullPath(root2)));

            // Corrupt own state is ignored rather than fatal.
            string corruptDir = Path.Combine(baseDir, "assistant-corrupt");
            Directory.CreateDirectory(corruptDir);
            File.WriteAllText(Path.Combine(corruptDir, "safe-files.json"), "not json", Encoding.UTF8);
            var corrupt = new SafeFiles(corruptDir, notify, confirm);
            Check("corrupt state starts empty", corrupt.Handle("файлы папки").Contains("не подключены"));
            corrupt.PickFolder = () => root1;
            Check("corrupt state can be replaced by adding root", corrupt.Handle("файлы добавить").Contains("подключена") && corrupt.Handle("файлы папки").Contains(Path.GetFullPath(root1)));

            Check("data folder still contains only own json", Directory.GetFileSystemEntries(assistant).Length == 1 && File.Exists(Path.Combine(assistant, "safe-files.json")));
        }
        catch (Exception e)
        {
            failures.Add("unexpected exception: " + e.GetType().Name + ": " + e.Message);
        }
        finally
        {
            try
            {
                if (Directory.Exists(junction) && !RemoveDirectoryW(junction))
                {
                    try { Directory.Delete(junction, false); } catch (Exception) { }
                }
                if (!Directory.Exists(junction)) Directory.Delete(baseDir, true);
            }
            catch (Exception) { }
        }

        note = passed + "/" + total + " passed" + (failures.Count > 0 ? "; failed: " + string.Join(", ", failures) : "");
        return failures.Count == 0;
    }

    static string LineStarting(string text, string prefix)
    {
        if (text == null) return null;
        foreach (string line in text.Replace("\r", "").Split('\n'))
            if (line.StartsWith(prefix, StringComparison.Ordinal)) return line.Substring(prefix.Length).Trim();
        return null;
    }

    // ---------------------------------------------------------------------
    // Owned-fixture junction creation without shelling out to cmd or mklink.

    static bool TryCreateJunction(string linkPath, string targetPath, out int error)
    {
        error = 0;
        try { Directory.CreateDirectory(linkPath); }
        catch (Exception) { error = -1; return false; }
        IntPtr handle = CreateFileW(linkPath, 0x40000000, 0x00000007, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
        if (handle == new IntPtr(-1)) { error = Marshal.GetLastWin32Error(); return false; }
        try
        {
            string substitute = "\\??\\" + targetPath;
            byte[] subBytes = Encoding.Unicode.GetBytes(substitute);
            byte[] printBytes = Encoding.Unicode.GetBytes(targetPath);
            int printOffset = subBytes.Length + 2;
            int pathBufferLength = printOffset + printBytes.Length + 2;
            int dataLength = 8 + pathBufferLength;
            byte[] buffer = new byte[8 + dataLength];
            buffer[0] = 0x03; buffer[1] = 0x00; buffer[2] = 0x00; buffer[3] = 0xA0; // IO_REPARSE_TAG_MOUNT_POINT
            buffer[4] = (byte)(dataLength & 0xFF);
            buffer[5] = (byte)((dataLength >> 8) & 0xFF);
            buffer[10] = (byte)(subBytes.Length & 0xFF);
            buffer[11] = (byte)((subBytes.Length >> 8) & 0xFF);
            buffer[12] = (byte)(printOffset & 0xFF);
            buffer[13] = (byte)((printOffset >> 8) & 0xFF);
            buffer[14] = (byte)(printBytes.Length & 0xFF);
            buffer[15] = (byte)((printBytes.Length >> 8) & 0xFF);
            Buffer.BlockCopy(subBytes, 0, buffer, 16, subBytes.Length);
            Buffer.BlockCopy(printBytes, 0, buffer, 16 + printOffset, printBytes.Length);
            int returned;
            if (!DeviceIoControl(handle, 0x000900A4, buffer, buffer.Length, IntPtr.Zero, 0, out returned, IntPtr.Zero))
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }
            return true;
        }
        finally { CloseHandle(handle); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, byte[] lpInBuffer, int nInBufferSize,
        IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "RemoveDirectoryW")]
    static extern bool RemoveDirectoryW(string lpPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateHardLinkW")]
    static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);
}
