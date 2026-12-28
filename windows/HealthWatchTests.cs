using System;
using System.Collections.Generic;
using System.IO;

/// Focused checks for HealthWatch using a simulated sensor and temporary folders.
internal static class HealthWatchTests
{
    public static void Run()
    {
        var failures = new List<string>();
        int passed = 0, total = 0;
        Action<string, bool> check = (name, ok) => { total++; if (ok) passed++; else failures.Add(name); };
        string root = Path.Combine(Path.GetTempPath(), "catcursor-healthwatch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            UnrelatedAndHelp(root, check);
            StatusAndMissingSensor(root, check);
            ThresholdFlow(root, check);
            MetricThresholds(root, check);
            ProcessWatchFlow(root, check);
            CancelAndRevoke(root, check);
            CorruptState(root, check);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
        if (failures.Count > 0)
            throw new InvalidOperationException("HealthWatch tests failed: " + passed + "/" + total + " passed; failed: " + string.Join("; ", failures));
    }

    static string Subdir(string root, string name)
    {
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    static HealthWatch.Sample LowSample()
    {
        return new HealthWatch.Sample
        {
            CpuPercent = 10,
            MemoryPercent = 40,
            MemoryUsedMb = 6400,
            MemoryTotalMb = 16000,
            Disks = new[] { new HealthWatch.DiskSample { Name = "C:", UsedPercent = 30, FreeGb = 140, TotalGb = 200 } }
        };
    }

    static void UnrelatedAndHelp(string root, Action<string, bool> check)
    {
        string dir = Subdir(root, "unrelated");
        var hw = new HealthWatch(dir, _ => { }, _ => true);
        check("unrelated text returns null", hw.Handle("привет") == null && hw.Handle("как дела") == null && hw.Handle("мониторинг") == null && hw.Handle("следи") == null && hw.Handle("не следи") == null && hw.Handle("") == null && hw.Handle(null) == null);
        check("help lists Russian examples", HealthWatch.Help.Contains("здоровье") && HealthWatch.Help.Contains("монитор цп 85") && HealthWatch.Help.Contains("монитор список") && HealthWatch.Help.Contains("следи за процессом chrome") && HealthWatch.Help.Contains("\n"));
        check("bare monitor returns help", hw.Handle("монитор") == HealthWatch.Help && hw.Handle("МОНИТОР?") == HealthWatch.Help && hw.Handle("монитор: список") != null && hw.Handle("монитор: список").Contains("Мониторинг"));
        check("unknown monitor command is handled", hw.Handle("монитор абракадабра") != null);
        check("read-only handles write nothing", Directory.GetFiles(dir).Length == 0);
        var silent = new HealthWatch(dir, null, null, LowSample);
        string status = silent.Handle("здоровье");
        check("null callbacks are safe", status != null && status.Contains("ЦП") && silent.Handle("монитор цп 80") == "Мониторинг не включён.");
        silent.Handle("следи за процессом x");
        silent.Tick(new DateTime(2026, 1, 1, 10, 0, 0), new HashSet<string> { "x" });
        silent.Tick(new DateTime(2026, 1, 1, 10, 0, 5), new HashSet<string>());
        check("null notify is safe on process exit", !silent.Handle("монитор список").Contains("x"));
    }

    static void StatusAndMissingSensor(string root, Action<string, bool> check)
    {
        string dir = Subdir(root, "status");
        var sample = new HealthWatch.Sample
        {
            CpuPercent = 12.4,
            MemoryPercent = 47,
            MemoryUsedMb = 7520,
            MemoryTotalMb = 16000,
            Disks = new[]
            {
                new HealthWatch.DiskSample { Name = "C:", UsedPercent = 61.4, FreeGb = 120, TotalGb = 310 },
                new HealthWatch.DiskSample { Name = "D:", UsedPercent = null }
            }
        };
        int reads = 0;
        var hw = new HealthWatch(dir, _ => { }, _ => true, () => { reads++; return sample; });
        string all = hw.Handle("здоровье");
        check("status reports cpu memory disks", all != null && all.Contains("ЦП: 12%") && all.Contains("Память: 47%") && all.Contains("C: 61%") && all.Contains("D: нет данных") && all.Contains("ГБ"));
        string cpu = hw.Handle("здоровье цп");
        check("status cpu subset", cpu != null && cpu.Contains("ЦП") && !cpu.Contains("Память") && !cpu.Contains("Диски"));
        string mem = hw.Handle("ЗДОРОВЬЕ ПАМЯТЬ");
        check("status memory subset", mem != null && mem.Contains("Память") && !mem.Contains("ЦП"));
        string disks = hw.Handle("здоровье диски");
        check("status disks subset", disks != null && disks.Contains("Диски") && disks.Contains("C:") && !disks.Contains("ЦП"));
        check("status samples once per request and writes nothing", reads == 4 && Directory.GetFiles(dir).Length == 0);
        string unknown = hw.Handle("здоровье погода");
        check("unknown health topic is handled without sampling", unknown != null && reads == 4);

        var missing = new HealthWatch.Sample { CpuPercent = null, MemoryPercent = null, Disks = null };
        var hwMissing = new HealthWatch(dir, _ => { }, _ => true, () => missing);
        string text = hwMissing.Handle("здоровье");
        check("missing sensors are reported", text != null && text.Contains("ЦП: датчик недоступен") && text.Contains("Память: датчик недоступен") && text.Contains("Диски: датчик недоступен"));
        var hwThrow = new HealthWatch(dir, _ => { }, _ => true, () => { throw new InvalidOperationException("sensor"); });
        string failed = hwThrow.Handle("здоровье");
        check("sensor exception is handled", failed != null && failed.Contains("Не удалось"));
        hwThrow.Tick(new DateTime(2026, 1, 1, 12, 0, 0), new HashSet<string>());
        check("sensor exception does not break tick", true);
    }

    static void ThresholdFlow(string root, Action<string, bool> check)
    {
        string dir = Subdir(root, "threshold");
        var sample = new HealthWatch.Sample { CpuPercent = 10, MemoryPercent = 40, Disks = new HealthWatch.DiskSample[0] };
        var msgs = new List<string>();
        int confirms = 0;
        bool allow = false;
        var hw = new HealthWatch(dir, m => msgs.Add(m), prompt => { confirms++; return allow && prompt.Length > 0; }, () => sample);
        DateTime t = new DateTime(2026, 1, 1, 10, 0, 0);
        var running = new HashSet<string>();

        string declined = hw.Handle("монитор цп 85");
        check("threshold asks confirmation", declined != null && confirms == 1 && declined.Contains("не включён"));
        check("declined opt-in writes nothing", Directory.GetFiles(dir).Length == 0);
        sample.CpuPercent = 95;
        hw.Tick(t, running);
        check("declined opt-in does not alert", msgs.Count == 0);

        check("invalid thresholds do not confirm or write",
            hw.Handle("монитор цп 0") != null && hw.Handle("монитор цп 101") != null && hw.Handle("монитор цп abc") != null && hw.Handle("монитор цп") != null &&
            confirms == 1 && Directory.GetFiles(dir).Length == 0);

        allow = true;
        string enabled = hw.Handle("монитор цп 85");
        check("confirmed threshold is saved", enabled != null && enabled.Contains("включён") && enabled.Contains("85") && confirms == 2);
        string[] files = Directory.GetFiles(dir);
        check("only own json file is written", files.Length == 1 && Path.GetFileName(files[0]) == "healthwatch.json");

        msgs.Clear();
        sample.CpuPercent = 90;
        hw.Tick(t, running);
        check("cpu above threshold alerts once", msgs.Count == 1 && msgs[0].Contains("ЦП") && msgs[0].Contains("90") && msgs[0].Contains("85"));
        sample.CpuPercent = 95;
        hw.Tick(t.AddSeconds(5), running);
        check("duplicate cpu alert is suppressed", msgs.Count == 1);
        sample.CpuPercent = 84;
        hw.Tick(t.AddSeconds(10), running);
        sample.CpuPercent = 90;
        hw.Tick(t.AddSeconds(15), running);
        check("cpu alert repeats after recovery", msgs.Count == 2);
        sample.CpuPercent = null;
        hw.Tick(t.AddSeconds(20), running);
        sample.CpuPercent = 95;
        hw.Tick(t.AddSeconds(25), running);
        check("missing cpu sample does not duplicate alert", msgs.Count == 2);

        string second = hw.Handle("монитор память 90");
        check("persisted opt-in skips confirmation", second != null && confirms == 2 && second.Contains("90"));
        var msgs2 = new List<string>();
        int confirms2 = 0;
        var reloaded = new HealthWatch(dir, m => msgs2.Add(m), _ => { confirms2++; return false; }, () => sample);
        sample.CpuPercent = 96;
        reloaded.Tick(t.AddSeconds(30), running);
        check("threshold persists across restart", reloaded.Handle("монитор список").Contains("Порог ЦП: 85%") && reloaded.Handle("монитор список").Contains("Порог памяти: 90%") && msgs2.Count == 1 && confirms2 == 0);
        string diskSet = reloaded.Handle("монитор диск 80");
        check("reloaded opt-in does not re-confirm", diskSet != null && diskSet.Contains("80") && confirms2 == 0 && reloaded.Handle("монитор список").Contains("Порог диска: 80%"));

        string cancelled = reloaded.Handle("монитор отмена цп");
        check("threshold cancellation persists", cancelled != null && cancelled.Contains("отменён") && !reloaded.Handle("монитор список").Contains("Порог ЦП"));
        check("cancelling missing threshold is safe", reloaded.Handle("монитор отмена цп") != null && reloaded.Handle("монитор отмена цп").Contains("не задан"));
        msgs2.Clear();
        reloaded.Tick(t.AddSeconds(35), running);
        check("cancelled cpu threshold stays quiet", msgs2.Count == 0);

        string off = reloaded.Handle("монитор выкл");
        check("monitor can be disabled", off != null && off.Contains("выключен") && reloaded.Handle("монитор список").Contains("выключен"));
        sample.MemoryPercent = 99;
        sample.Disks = new[] { new HealthWatch.DiskSample { Name = "C:", UsedPercent = 99 } };
        reloaded.Tick(t.AddSeconds(40), running);
        check("disabled monitor stays quiet", msgs2.Count == 0);
        int confirms3 = 0;
        var afterRevoke = new HealthWatch(dir, _ => { }, _ => { confirms3++; return false; }, () => sample);
        string reconfirm = afterRevoke.Handle("монитор цп 70");
        check("disabling revokes persisted opt-in", reconfirm != null && reconfirm.Contains("не включён") && confirms3 == 1);
    }

    static void MetricThresholds(string root, Action<string, bool> check)
    {
        string dir = Subdir(root, "metrics");
        var sample = new HealthWatch.Sample
        {
            CpuPercent = 10,
            MemoryPercent = 50,
            Disks = new[]
            {
                new HealthWatch.DiskSample { Name = "C:", UsedPercent = 40 },
                new HealthWatch.DiskSample { Name = "D:", UsedPercent = 30 }
            }
        };
        var msgs = new List<string>();
        int confirms = 0;
        var hw = new HealthWatch(dir, m => msgs.Add(m), _ => { confirms++; return true; }, () => sample);
        DateTime t = new DateTime(2026, 1, 1, 11, 0, 0);
        var running = new HashSet<string>();
        hw.Handle("монитор память 80");
        hw.Handle("монитор диск 70");
        check("memory and disk thresholds share opt-in", confirms == 1);

        sample.MemoryPercent = 85;
        hw.Tick(t, running);
        check("memory threshold alerts", msgs.Count == 1 && msgs[0].Contains("Память") && msgs[0].Contains("85") && msgs[0].Contains("80"));
        hw.Tick(t.AddSeconds(5), running);
        check("duplicate memory alert is suppressed", msgs.Count == 1);
        sample.MemoryPercent = 79;
        hw.Tick(t.AddSeconds(10), running);
        sample.MemoryPercent = 85;
        hw.Tick(t.AddSeconds(15), running);
        check("memory alert repeats after recovery", msgs.Count == 2);

        msgs.Clear();
        sample.Disks = new[] { new HealthWatch.DiskSample { Name = "C:", UsedPercent = 75 }, new HealthWatch.DiskSample { Name = "D:", UsedPercent = 30 } };
        hw.Tick(t.AddSeconds(20), running);
        check("disk threshold alerts per drive", msgs.Count == 1 && msgs[0].Contains("Диск C:") && msgs[0].Contains("75") && msgs[0].Contains("70"));
        hw.Tick(t.AddSeconds(25), running);
        check("duplicate disk alert is suppressed", msgs.Count == 1);
        sample.Disks = new[] { new HealthWatch.DiskSample { Name = "C:", UsedPercent = 75 }, new HealthWatch.DiskSample { Name = "D:", UsedPercent = 88 } };
        hw.Tick(t.AddSeconds(30), running);
        check("second drive above threshold alerts separately", msgs.Count == 2 && msgs[1].Contains("Диск D:"));
        sample.Disks = new[] { new HealthWatch.DiskSample { Name = "C:", UsedPercent = 75 }, new HealthWatch.DiskSample { Name = "D:", UsedPercent = 50 } };
        hw.Tick(t.AddSeconds(35), running);
        sample.Disks = new[] { new HealthWatch.DiskSample { Name = "C:", UsedPercent = 75 }, new HealthWatch.DiskSample { Name = "D:", UsedPercent = 88 } };
        hw.Tick(t.AddSeconds(40), running);
        check("disk alert resets after recovery only for that drive", msgs.Count == 3 && msgs[2].Contains("Диск D:"));
        sample.Disks = new[] { new HealthWatch.DiskSample { Name = "C:", UsedPercent = 75 }, new HealthWatch.DiskSample { Name = "D:", UsedPercent = null } };
        hw.Tick(t.AddSeconds(45), running);
        check("missing disk reading does not duplicate alert", msgs.Count == 3);
        sample.Disks = new HealthWatch.DiskSample[0];
        hw.Tick(t.AddSeconds(50), running);
        sample.Disks = new[] { new HealthWatch.DiskSample { Name = "C:", UsedPercent = 75 } };
        hw.Tick(t.AddSeconds(55), running);
        check("removed drive resets its alert latch", msgs.Count == 4 && msgs[3].Contains("Диск C:"));
    }

    static void ProcessWatchFlow(string root, Action<string, bool> check)
    {
        string dir = Subdir(root, "process");
        var sample = new HealthWatch.Sample { CpuPercent = 10, MemoryPercent = 40, Disks = new HealthWatch.DiskSample[0] };
        int reads = 0;
        var msgs = new List<string>();
        int confirms = 0;
        var hw = new HealthWatch(dir, m => msgs.Add(m), _ => { confirms++; return true; }, () => { reads++; return sample; });
        DateTime t = new DateTime(2026, 1, 1, 12, 0, 0);

        string added = hw.Handle("следи за процессом CHROME.EXE");
        check("process watch normalizes exe and case", added != null && added.Contains("CHROME") && confirms == 0);
        check("process watch duplicate is handled", hw.Handle("следи за процессом chrome") != null && hw.Handle("монитор список").Contains("CHROME"));
        check("process watch rejects paths", hw.Handle("следи за процессом C:\\Windows\\cmd.exe") != null && !hw.Handle("монитор список").Contains("cmd"));
        check("process watch rejects empty name", hw.Handle("следи за процессом") != null);
        check("process watchers do not confirm or sample", confirms == 0 && reads == 0);

        hw.Tick(t, new HashSet<string> { "chrome" });
        check("process watch arms when running", msgs.Count == 0 && hw.Handle("монитор список").Contains("CHROME"));
        hw.Tick(t.AddSeconds(5), new HashSet<string>(StringComparer.Ordinal) { "Chrome" });
        check("running basenames match case-insensitively", msgs.Count == 0);
        hw.Tick(t.AddSeconds(10), new HashSet<string>());
        check("process exit alerts once", msgs.Count == 1 && msgs[0].Contains("CHROME") && msgs[0].Contains("завершён"));
        check("process removed after exit", !hw.Handle("монитор список").Contains("CHROME"));
        hw.Tick(t.AddSeconds(15), new HashSet<string>());
        check("process exit is not duplicated", msgs.Count == 1);

        hw.Handle("следи за процессом render");
        hw.Tick(t.AddSeconds(20), new HashSet<string>());
        check("unseen process does not alert", msgs.Count == 1 && hw.Handle("монитор список").Contains("render"));
        string removed = hw.Handle("не следи за процессом RENDER.EXE");
        check("process watch can be cancelled", removed != null && !hw.Handle("монитор список").Contains("render"));
        check("cancelling absent process is handled", hw.Handle("не следи за процессом render") != null);

        hw.Handle("следи за процессом CaseJob");
        hw.Tick(t.AddSeconds(25), new HashSet<string>(StringComparer.Ordinal) { "casejob" });
        check("case-sensitive running set still arms", msgs.Count == 1);
        hw.Tick(t.AddSeconds(30), new HashSet<string>(StringComparer.Ordinal) { "casejob" });
        hw.Tick(t.AddSeconds(35), new HashSet<string>());
        check("case-sensitive running set detects exit", msgs.Count == 2 && msgs[1].Contains("CaseJob") && msgs[1].Contains("завершён"));

        hw.Handle("следи за процессом job");
        hw.Tick(t.AddSeconds(40), new HashSet<string> { "job" });
        var msgs2 = new List<string>();
        int confirms2 = 0;
        var reloaded = new HealthWatch(dir, m => msgs2.Add(m), _ => { confirms2++; return false; }, () => sample);
        check("armed process watch persists", reloaded.Handle("монитор список").Contains("job"));
        reloaded.Tick(t.AddSeconds(45), new HashSet<string>());
        check("persisted armed watch alerts once on exit", msgs2.Count == 1 && msgs2[0].Contains("job") && msgs2[0].Contains("завершён") && !reloaded.Handle("монитор список").Contains("job") && confirms2 == 0);
        reloaded.Tick(t.AddSeconds(50), new HashSet<string>());
        check("persisted exit watch removed without duplicate", msgs2.Count == 1);
    }

    static void CancelAndRevoke(string root, Action<string, bool> check)
    {
        string dir = Subdir(root, "cancel");
        var sample = new HealthWatch.Sample
        {
            CpuPercent = 95,
            MemoryPercent = 95,
            Disks = new[] { new HealthWatch.DiskSample { Name = "C:", UsedPercent = 95 } }
        };
        var msgs = new List<string>();
        var hw = new HealthWatch(dir, m => msgs.Add(m), _ => true, () => sample);
        DateTime t = new DateTime(2026, 1, 1, 13, 0, 0);
        hw.Handle("монитор цп 50");
        hw.Handle("монитор память 60");
        hw.Handle("монитор диск 70");
        hw.Handle("следи за процессом task");
        hw.Tick(t, new HashSet<string> { "task" });
        check("all configured alerts fire once", msgs.Count == 3 && msgs.Exists(m => m.Contains("ЦП")) && msgs.Exists(m => m.Contains("Память")) && msgs.Exists(m => m.Contains("Диск C:")));
        check("list shows everything", hw.Handle("монитор список").Contains("Порог ЦП: 50%") && hw.Handle("монитор список").Contains("Порог памяти: 60%") && hw.Handle("монитор список").Contains("Порог диска: 70%") && hw.Handle("монитор список").Contains("task"));
        string cleared = hw.Handle("монитор отмена всё");
        check("cancel all clears thresholds and processes", cleared != null && cleared.Contains("отменены") && hw.Handle("монитор список").Contains("Пороги: нет") && hw.Handle("монитор список").Contains("Процессы: нет"));
        msgs.Clear();
        hw.Tick(t.AddSeconds(5), new HashSet<string>());
        check("cancel all silences future alerts", msgs.Count == 0);
        check("cancel all with nothing is safe", hw.Handle("монитор отмена всё") != null);
        check("bare cancel asks for target", hw.Handle("монитор отмена") != null);
        string off = hw.Handle("монитор выкл");
        check("disable after cancel all is safe", off != null && off.Contains("выключен"));
        int confirms = 0;
        var reloaded = new HealthWatch(dir, _ => { }, _ => { confirms++; return false; }, () => sample);
        check("cancel all persisted empty state", reloaded.Handle("монитор список").Contains("Пороги: нет") && reloaded.Handle("монитор список").Contains("Процессы: нет"));
        string reconfirm = reloaded.Handle("монитор цп 70");
        check("disabled empty state asks confirmation again", reconfirm != null && reconfirm.Contains("не включён") && confirms == 1);
    }

    static void CorruptState(string root, Action<string, bool> check)
    {
        string dir = Subdir(root, "corrupt");
        string path = Path.Combine(dir, "healthwatch.json");
        File.WriteAllText(path, "not json");
        var sample = LowSample();
        var msgs = new List<string>();
        int confirms = 0;
        var hw = new HealthWatch(dir, m => msgs.Add(m), _ => { confirms++; return true; }, () => sample);
        string list = hw.Handle("монитор список");
        check("corrupt state loads defaults", list != null && list.Contains("выключен") && list.Contains("Пороги: нет") && hw.Handle("здоровье").Contains("ЦП"));
        hw.Tick(new DateTime(2026, 1, 1, 14, 0, 0), new HashSet<string>());
        check("corrupt state tick is quiet", msgs.Count == 0);
        string saved = hw.Handle("монитор цп 70");
        check("corrupt state is replaced on next save", saved != null && saved.Contains("включён") && confirms == 1);
        var reloaded = new HealthWatch(dir, _ => { }, _ => false, () => sample);
        check("saved state reloads after corruption", reloaded.Handle("монитор список").Contains("Порог ЦП: 70%"));
        File.WriteAllText(path, "{\"enabled\":true,\"cpu\":500,\"memory\":-3,\"disk\":0,\"watches\":[{\"name\":\"../bad\",\"armed\":true},{\"name\":\"ok\",\"armed\":true}]}");
        var sanitized = new HealthWatch(dir, _ => { }, _ => false, () => sample);
        string text = sanitized.Handle("монитор список");
        check("invalid persisted values are sanitized", text.Contains("Пороги: нет") && text.Contains("ok") && !text.Contains("bad"));
    }
}
