using System;
using System.Collections.Generic;
using System.IO;

/// Focused checks for Reminders: parsing, schedules, persistence, resume catch-up and process transitions.
static class RemindersTests
{
    static HashSet<string> Set(params string[] names)
    {
        return new HashSet<string>(names ?? new string[0], StringComparer.OrdinalIgnoreCase);
    }

    static string Sub(string root, string name)
    {
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void Run()
    {
        var failures = new List<string>();
        int checks = 0;
        void Expect(bool ok, string name)
        {
            checks++;
            if (!ok) failures.Add(name);
        }

        string root = Path.Combine(Path.GetTempPath(), "catcursor-reminders-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        DateTime t0 = new DateTime(2026, 3, 2, 10, 0, 0);       // Monday
        try
        {
            // Parsing, relative one-time reminder, unrelated text.
            {
                string dir = Sub(root, "parse");
                var notes = new List<string>();
                var r = new Reminders(dir, notes.Add, q => true);
                r.Tick(t0, Set());
                Expect(r.Handle(null) == null, "null is unrelated");
                Expect(r.Handle("") == null, "empty is unrelated");
                Expect(r.Handle("привет, как дела?") == null, "ordinary text is unrelated");
                Expect(r.Handle("напомнить о встрече") == null, "напомнить is unrelated");
                Expect(r.Handle("расскажи про напоминания") == null, "mentioning reminders is unrelated");
                string add = r.Handle("напомни через 5 минут выпить чай");
                Expect(add != null && add.Contains("#1") && add.Contains("выпить чай"), "adds relative reminder #1");
                string bad = r.Handle("напомни ерунда");
                string afterBad = r.Handle("напомни список");
                Expect(bad != null && !afterBad.Contains("ерунда") && afterBad.Contains("#1") && !afterBad.Contains("#2"), "invalid reminder is handled without adding");
                r.Tick(t0.AddMinutes(4).AddSeconds(59), Set());
                Expect(notes.Count == 0, "relative reminder not early");
                r.Tick(t0.AddMinutes(5), Set());
                Expect(notes.Count == 1 && notes[0].Contains("выпить чай"), "relative reminder fires on time once");
                r.Tick(t0.AddMinutes(5).AddSeconds(5), Set());
                r.Tick(t0.AddHours(1), Set());
                Expect(notes.Count == 1, "one-time reminder does not repeat");
                Expect(r.Handle("напомни список").Contains("нет"), "fired one-time reminder removed");
            }

            // Absolute time, explicit dates and past rejection.
            {
                string dir = Sub(root, "absolute");
                var notes = new List<string>();
                var r = new Reminders(dir, notes.Add, q => true);
                r.Tick(t0, Set());
                Expect(r.Handle("напомни в 18:00 позвонить маме").Contains("#1"), "adds time-of-day reminder");
                Expect(r.Handle("напомни 25.12 18:00 купить подарок").Contains("#2"), "adds day.month reminder");
                Expect(r.Handle("напомни завтра в 08:15 зарядка").Contains("#3"), "adds tomorrow reminder");
                Expect(r.Handle("напомни 2026-03-03 09:30 встреча").Contains("#4"), "adds iso date reminder");
                string past = r.Handle("напомни 01.01.2020 10:00 старое");
                string list = r.Handle("напомни список");
                Expect(past != null && !list.Contains("старое") && list.Contains("купить подарок"), "past explicit date rejected");
                r.Tick(new DateTime(2026, 3, 2, 18, 0, 0), Set());
                Expect(notes.Count == 1 && notes[0].Contains("позвонить маме"), "time-of-day fires same day");
                r.Tick(new DateTime(2026, 3, 3, 8, 15, 0), Set());
                Expect(notes.Count == 2 && notes[1].Contains("зарядка"), "tomorrow reminder fires");
                r.Tick(new DateTime(2026, 3, 3, 9, 30, 0), Set());
                Expect(notes.Count == 3 && notes[2].Contains("встреча"), "iso date fires");
                r.Tick(new DateTime(2026, 12, 25, 18, 0, 0), Set());
                Expect(notes.Count == 4 && notes[3].Contains("купить подарок"), "day.month fires in current year");
            }

            // Rollover of bare time and yearless date.
            {
                string dir = Sub(root, "roll");
                var notes = new List<string>();
                var r = new Reminders(dir, notes.Add, q => true);
                r.Tick(new DateTime(2026, 3, 2, 19, 0, 0), Set());
                Expect(r.Handle("напомни в 08:00 утренний чай").Contains("#1"), "adds bare time");
                r.Tick(new DateTime(2026, 3, 2, 23, 0, 0), Set());
                Expect(notes.Count == 0, "past time-of-day rolls to tomorrow");
                r.Tick(new DateTime(2026, 3, 3, 8, 0, 0), Set());
                Expect(notes.Count == 1 && notes[0].Contains("утренний чай"), "rolled time-of-day fires next morning");
                r.Tick(new DateTime(2026, 12, 26, 10, 0, 0), Set());
                Expect(r.Handle("напомни 25.12 09:00 календарь").Contains("#2"), "adds yearless date");
                r.Tick(new DateTime(2027, 12, 25, 9, 0, 0), Set());
                Expect(notes.Count == 2 && notes[1].Contains("календарь"), "yearless date past this year rolls to next year");
            }

            // Daily and weekly schedules.
            {
                string dir = Sub(root, "repeat");
                var notes = new List<string>();
                var r = new Reminders(dir, notes.Add, q => true);
                r.Tick(new DateTime(2026, 3, 2, 8, 0, 0), Set());
                Expect(r.Handle("напомни каждый день в 09:00 зарядка").Contains("#1"), "adds daily");
                Expect(r.Handle("напомни по понедельникам в 10:00 планёрка").Contains("#2"), "adds weekly");
                r.Tick(new DateTime(2026, 3, 2, 8, 30, 0), Set());
                Expect(notes.Count == 0, "repeat not early");
                r.Tick(new DateTime(2026, 3, 2, 9, 0, 0), Set());
                Expect(notes.Count == 1 && notes[0].Contains("зарядка"), "daily fires");
                r.Tick(new DateTime(2026, 3, 2, 9, 5, 0), Set());
                Expect(notes.Count == 1, "daily fires once per due");
                r.Tick(new DateTime(2026, 3, 2, 10, 0, 0), Set());
                Expect(notes.Count == 2 && notes[1].Contains("планёрка"), "weekly fires on Monday");
                r.Tick(new DateTime(2026, 3, 3, 9, 0, 0), Set());
                Expect(notes.Count == 3 && notes[2].Contains("зарядка"), "daily fires next day");
                r.Tick(new DateTime(2026, 3, 3, 10, 0, 0), Set());
                Expect(notes.Count == 3, "weekly silent on Tuesday");
                r.Tick(new DateTime(2026, 3, 4, 9, 0, 0), Set());
                Expect(notes.Count == 4 && notes[3].Contains("зарядка"), "daily continues");
                r.Tick(new DateTime(2026, 3, 9, 10, 0, 0), Set());
                Expect(notes.Count == 5 && notes[4].Contains("планёрка"), "weekly fires next Monday and missed daily repeats are skipped");
                string list = r.Handle("напомни список");
                Expect(list.Contains("каждый день в 09:00 — зарядка") && list.Contains("по понедельникам в 10:00 — планёрка"), "list formats repeats");
            }

            // Repeat grace and skipping missed occurrences on a long gap.
            {
                string dir = Sub(root, "grace");
                var notes = new List<string>();
                var r = new Reminders(dir, notes.Add, q => true);
                r.Tick(new DateTime(2026, 3, 2, 8, 59, 0), Set());
                r.Handle("напомни каждый день в 09:00 зарядка");
                r.Tick(new DateTime(2026, 3, 2, 9, 0, 30), Set());
                Expect(notes.Count == 1 && notes[0].Contains("зарядка"), "daily fires within grace after due");
                r.Tick(new DateTime(2026, 3, 5, 9, 5, 0), Set());
                Expect(notes.Count == 1, "missed daily repeats are skipped");
                r.Tick(new DateTime(2026, 3, 6, 9, 0, 0), Set());
                Expect(notes.Count == 2 && notes[1].Contains("зарядка"), "daily resumes at next due after skipped repeats");
            }

            // Reload: one-time catch-up once, missed repeats skipped, persistence intact.
            {
                string dir = Sub(root, "reload");
                var notes1 = new List<string>();
                var r1 = new Reminders(dir, notes1.Add, q => true);
                r1.Tick(t0, Set("explorer"));
                r1.Handle("напомни через 5 минут выпить чай");
                r1.Handle("напомни каждый день в 09:00 зарядка");
                r1.Handle("напомни по понедельникам в 10:00 планёрка");
                r1.Handle("напомни при запуске chrome открыть почту");
                string[] files = Directory.GetFiles(dir);
                Expect(files.Length == 1 && Path.GetFileName(files[0]) == "reminders.json", "only own reminders.json is written");
                var notes2 = new List<string>();
                var r2 = new Reminders(dir, notes2.Add, q => true);
                Expect(notes2.Count == 0, "reload constructor does not notify");
                r2.Tick(new DateTime(2026, 3, 3, 11, 0, 0), Set("explorer"));
                Expect(notes2.Count == 1 && notes2[0].Contains("выпить чай"), "resume catches up overdue one-time once");
                r2.Tick(new DateTime(2026, 3, 3, 11, 5, 0), Set("explorer"));
                Expect(notes2.Count == 1, "catch-up happens only once");
                r2.Tick(new DateTime(2026, 3, 4, 9, 0, 0), Set("explorer"));
                Expect(notes2.Count == 2 && notes2[1].Contains("зарядка"), "missed repeat skipped on reload then fires at next due");
                string list = r2.Handle("напомни список");
                Expect(list.Contains("зарядка") && list.Contains("планёрка") && list.Contains("открыть почту") && !list.Contains("выпить чай"), "list after reload keeps only pending");
                var notes3 = new List<string>();
                var r3 = new Reminders(dir, notes3.Add, q => true);
                r3.Tick(new DateTime(2026, 3, 4, 12, 0, 0), Set("explorer"));
                Expect(notes3.Count == 0, "fired one-time reminder stays removed after reload");
            }

            // Process start and exit transitions across ticks and reload baseline.
            {
                string dir = Sub(root, "process");
                var notes = new List<string>();
                var r = new Reminders(dir, notes.Add, q => true);
                r.Tick(t0, Set("explorer"));
                r.Handle("напомни при запуске chrome открыть почту");
                r.Handle("напомни при завершении Notepad.exe сохранить работу");
                r.Tick(t0.AddMinutes(1), Set("explorer"));
                Expect(notes.Count == 0, "process reminder silent without transition");
                r.Tick(t0.AddMinutes(2), Set("explorer", "Chrome"));
                Expect(notes.Count == 1 && notes[0].Contains("открыть почту"), "start fires on launch case-insensitively");
                r.Tick(t0.AddMinutes(3), Set("explorer", "chrome"));
                Expect(notes.Count == 1, "start does not repeat while process stays open");
                r.Tick(t0.AddMinutes(4), Set("explorer", "chrome", "notepad"));
                Expect(notes.Count == 1, "adding another process does not fire exit");
                r.Tick(t0.AddMinutes(5), Set("explorer", "chrome"));
                Expect(notes.Count == 2 && notes[1].Contains("сохранить работу"), "exit fires on close with .exe stripped");
                r.Tick(t0.AddMinutes(6), Set("explorer", "chrome"));
                Expect(notes.Count == 2, "exit does not repeat while process stays closed");
                r.Tick(t0.AddMinutes(7), Set("explorer"));
                Expect(notes.Count == 2, "start silent on close");
                r.Tick(t0.AddMinutes(8), Set("explorer", "chrome"));
                Expect(notes.Count == 3 && notes[2].Contains("открыть почту"), "process reminder persists across transitions");

                var notes2 = new List<string>();
                var r2 = new Reminders(dir, notes2.Add, q => true);
                r2.Tick(t0.AddHours(1), Set("explorer", "chrome", "notepad"));
                Expect(notes2.Count == 0, "reload baseline does not fire start or exit");
                r2.Tick(t0.AddHours(1).AddSeconds(5), Set("explorer", "chrome"));
                Expect(notes2.Count == 1 && notes2[0].Contains("сохранить работу"), "exit fires after reload baseline");
                r2.Tick(t0.AddHours(1).AddSeconds(10), Set("explorer"));
                Expect(notes2.Count == 1, "start silent when other process closes after reload");
            }

            // List, forget by id, confirmation, persistence.
            {
                string dir = Sub(root, "forget");
                var notes = new List<string>();
                int asked = 0;
                string question = "";
                bool answer = false;
                var r = new Reminders(dir, notes.Add, q => { asked++; question = q; return answer; });
                r.Tick(t0, Set());
                Expect(r.Handle("напомни через 10 минут первое").Contains("#1"), "adds first reminder");
                Expect(r.Handle("напомни через 20 минут второе").Contains("#2"), "adds second reminder");
                string list = r.Handle("напомни список");
                Expect(list.Contains("#1") && list.Contains("#2") && list.Contains("первое") && list.Contains("второе"), "list shows ids and texts");
                string cancelled = r.Handle("забудь 1");
                Expect(cancelled != null && asked == 1 && question.Contains("первое") && r.Handle("напомни список").Contains("первое"), "forget asks and keeps on No");
                answer = true;
                string gone = r.Handle("забудь 1");
                Expect(gone != null && asked == 2 && !r.Handle("напомни список").Contains("первое") && r.Handle("напомни список").Contains("второе"), "forget removes on Yes");
                Expect(r.Handle("забудь 99") != null && asked == 2, "unknown id does not ask confirmation");
                Expect(r.Handle("забудь abc") != null && asked == 2, "invalid id does not ask confirmation");

                var notes2 = new List<string>();
                int asked2 = 0;
                var r2 = new Reminders(dir, notes2.Add, q => { asked2++; return true; });
                r2.Tick(t0, Set());
                string list2 = r2.Handle("напомни список");
                Expect(list2.Contains("#2") && list2.Contains("второе") && !list2.Contains("первое"), "forget persisted after reload");
                Expect(r2.Handle("забудь напоминание #2") != null && asked2 == 1 && r2.Handle("напомни список").Contains("нет"), "forget accepts optional word and #id");
            }

            // Forget without a confirmation callback keeps the reminder.
            {
                string dir = Sub(root, "noconfirm");
                var notes = new List<string>();
                var r = new Reminders(dir, notes.Add, null);
                r.Tick(t0, Set());
                r.Handle("напомни через 5 минут без подтверждения");
                Expect(r.Handle("забудь 1") != null && r.Handle("напомни список").Contains("без подтверждения"), "forget without confirm keeps reminder");
            }

            // Every Help example must work as written.
            {
                Expect(!string.IsNullOrWhiteSpace(Reminders.Help) && Reminders.Help.Contains("\n"), "Help is multiline");
                string dir = Sub(root, "help");
                var notes = new List<string>();
                var r = new Reminders(dir, notes.Add, q => true);
                r.Tick(t0, Set());
                int examples = 0;
                foreach (string rawLine in Reminders.Help.Split('\n'))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line == "Напоминания:") continue;
                    if (line == "напомни список")
                    {
                        string list = r.Handle(line);
                        Expect(list != null && list.Contains("#1"), "Help list example works");
                        continue;
                    }
                    if (line == "забудь 1")
                    {
                        Expect(r.Handle(line) != null && !r.Handle("напомни список").Contains("выпить чай"), "Help forget example works");
                        continue;
                    }
                    string result = r.Handle(line);
                    Expect(result != null && result.Contains("#"), "Help example accepted: " + line);
                    examples++;
                }
                Expect(examples == 8, "Help lists all reminder kinds");
            }

            // Corrupt storage is ignored and recovery writes only the own file.
            {
                string dir = Sub(root, "corrupt");
                File.WriteAllText(Path.Combine(dir, "reminders.json"), "{ not valid json");
                var notes = new List<string>();
                var r = new Reminders(dir, notes.Add, q => true);
                r.Tick(t0, Set());
                Expect(r.Handle("напомни список").Contains("нет"), "corrupt json starts empty");
                Expect(r.Handle("напомни через 1 минуту после сбоя").Contains("#1"), "adds after corrupt json");
                string[] files = Directory.GetFiles(dir);
                Expect(files.Length == 1 && Path.GetFileName(files[0]) == "reminders.json", "corrupt recovery writes only own file");
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }

        if (failures.Count > 0)
            throw new Exception("Reminders SelfTest failed (" + failures.Count + "/" + checks + "): " + string.Join("; ", failures));
    }
}
