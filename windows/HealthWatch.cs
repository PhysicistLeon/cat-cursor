using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

/// Local computer health: resource status, opt-in threshold alerts and process completion watches.
internal sealed class HealthWatch
{
    public const string Help =
        "Здоровье и монитор:\n" +
        "здоровье — ЦП, память и диски\n" +
        "здоровье цп — также: память, диски\n" +
        "монитор цп 85 — оповещать при ЦП 85% и выше\n" +
        "монитор память 90 — оповещать при памяти 90% и выше\n" +
        "монитор диск 90 — оповещать при диске 90% и выше\n" +
        "монитор список — активные пороги и процессы\n" +
        "монитор отмена цп — также: память, диск, всё\n" +
        "монитор выкл — выключить пороги\n" +
        "следи за процессом chrome — сообщить о завершении\n" +
        "не следи за процессом chrome — отменить наблюдение\n" +
        "Пороги включают оповещения после подтверждения.";

    internal const string EnablePrompt = "Включить мониторинг нагрузки и оповещения?";

    internal sealed class Sample
    {
        public double? CpuPercent;
        public double? MemoryPercent;
        public double? MemoryUsedMb;
        public double? MemoryTotalMb;
        public DiskSample[] Disks;
    }

    internal sealed class DiskSample
    {
        public string Name;
        public double? UsedPercent;
        public double? FreeGb;
        public double? TotalGb;
    }

    sealed class Watch
    {
        public string Name;
        public bool Armed;
    }

    sealed class PersistedState
    {
        public bool enabled;
        public int cpu;
        public int memory;
        public int disk;
        public List<PersistedWatch> watches = new List<PersistedWatch>();
    }

    sealed class PersistedWatch
    {
        public string name = "";
        public bool armed;
    }

    enum Metric { Cpu, Memory, Disk }

    readonly string statePath;
    readonly Action<string> notify;
    readonly Func<string, bool> confirm;
    readonly Func<Sample> sampler;
    readonly List<Watch> watches = new List<Watch>();
    readonly HashSet<string> diskAlerted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    bool enabled, cpuAlerted, memoryAlerted;
    int cpuThreshold, memoryThreshold, diskThreshold;
    DateTime? lastAlertAt;

    public HealthWatch(string dir, Action<string> notify, Func<string, bool> confirm)
        : this(dir, notify, confirm, null) { }

    internal HealthWatch(string dir, Action<string> notify, Func<string, bool> confirm, Func<Sample> sampler)
    {
        this.notify = notify;
        this.confirm = confirm;
        this.sampler = sampler ?? SystemProbe.Read;
        try { statePath = string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, "healthwatch.json"); }
        catch { statePath = null; }
        Load();
    }

    /// Returns null for unrelated text; every handled request returns a Russian reply.
    public string Handle(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string t = text.Trim();
        if (HasPrefix(t, "здоровье")) return HandleHealth(Rest(t, "здоровье"));
        if (HasPrefix(t, "монитор")) return HandleMonitor(Rest(t, "монитор"));
        if (HasPrefix(t, "не следи за процессом")) return HandleUnwatch(Rest(t, "не следи за процессом"));
        if (HasPrefix(t, "следи за процессом")) return HandleWatch(Rest(t, "следи за процессом"));
        return null;
    }

    /// Called by the host on its UI thread. Sampling is cheap and never opens a process or network connection.
    public void Tick(DateTime now, HashSet<string> running)
    {
        TickThresholds(now);
        TickWatches(now, running);
    }

    public static void SelfTest()
    {
        HealthWatchTests.Run();
    }

    string HandleHealth(string raw)
    {
        string what = raw.Trim().Trim('?', '!', '.').Trim().ToLowerInvariant();
        bool all = what.Length == 0 || what == "всё" || what == "все";
        bool cpu = what == "цп" || what == "процессор";
        bool memory = what == "память" || what == "озу";
        bool disks = what == "диск" || what == "диски";
        if (!all && !cpu && !memory && !disks) return "Не понял запрос. Пример: здоровье цп";
        Sample s = ReadSample();
        if (s == null) return "Не удалось прочитать показатели системы.";
        if (all) return FormatCpu(s) + "\n" + FormatMemory(s) + "\n" + FormatDisks(s);
        if (cpu) return FormatCpu(s);
        if (memory) return FormatMemory(s);
        return FormatDisks(s);
    }

    string HandleMonitor(string raw)
    {
        string rest = raw.Trim();
        string bare = rest.Trim('?', '!', '.', ':');
        if (bare.Length == 0) return Help;
        int sp = IndexOfWhitespace(rest);
        string cmd = (sp < 0 ? rest : rest.Substring(0, sp)).ToLowerInvariant().Trim('?', '!', '.', ':');
        string tail = sp < 0 ? "" : rest.Substring(sp + 1).Trim();
        switch (cmd)
        {
            case "список":
                if (tail.Trim('?', '!', '.').Length > 0) return "Лишние слова. Пример: монитор список";
                return ListText();
            case "выкл":
            case "выключить":
                return DisableMonitor(tail);
            case "отмена":
            case "отменить":
                return CancelMonitor(tail);
            case "цп":
            case "процессор":
                return SetThreshold(Metric.Cpu, tail);
            case "память":
            case "озу":
                return SetThreshold(Metric.Memory, tail);
            case "диск":
            case "диски":
                return SetThreshold(Metric.Disk, tail);
            default:
                return "Не понял команду монитора. Пример: монитор цп 85";
        }
    }

    string SetThreshold(Metric metric, string raw)
    {
        if (!TryParseThreshold(raw, out int value))
            return "Укажите порог от 1 до 100%. Пример: " + ExampleFor(metric);
        bool wasEnabled = enabled;
        if (!wasEnabled)
        {
            bool yes = false;
            try { yes = confirm != null && confirm(EnablePrompt); }
            catch { yes = false; }
            if (!yes) return "Мониторинг не включён.";
        }
        int old = GetThreshold(metric);
        enabled = true;
        SetThresholdValue(metric, value);
        ResetLatch(metric);
        if (!TrySave())
        {
            enabled = wasEnabled;
            SetThresholdValue(metric, old);
            return "Не удалось сохранить настройки мониторинга.";
        }
        string reply = (wasEnabled ? "" : "Мониторинг включён. ") + "Порог " + ThresholdGenitive(metric) + ": " + value + "%.";
        return reply;
    }

    string DisableMonitor(string raw)
    {
        if (raw.Trim('?', '!', '.').Length > 0) return "Лишние слова. Пример: монитор выкл";
        if (!enabled && cpuThreshold == 0 && memoryThreshold == 0 && diskThreshold == 0) return "Мониторинг уже выключен.";
        bool oldEnabled = enabled;
        int oldCpu = cpuThreshold, oldMemory = memoryThreshold, oldDisk = diskThreshold;
        bool oldCpuAlert = cpuAlerted, oldMemoryAlert = memoryAlerted;
        var oldDisks = new HashSet<string>(diskAlerted, StringComparer.OrdinalIgnoreCase);
        enabled = false;
        cpuThreshold = memoryThreshold = diskThreshold = 0;
        cpuAlerted = memoryAlerted = false;
        diskAlerted.Clear();
        if (!TrySave())
        {
            enabled = oldEnabled;
            cpuThreshold = oldCpu; memoryThreshold = oldMemory; diskThreshold = oldDisk;
            cpuAlerted = oldCpuAlert; memoryAlerted = oldMemoryAlert;
            diskAlerted.Clear();
            foreach (string name in oldDisks) diskAlerted.Add(name);
            return "Не удалось сохранить настройки мониторинга.";
        }
        return "Мониторинг выключен.";
    }

    string CancelMonitor(string raw)
    {
        string target = raw.Trim().Trim('?', '!', '.').Trim().ToLowerInvariant();
        if (target.Length == 0) return "Укажите, что отменить: цп, память, диск или всё.";
        if (target == "цп" || target == "процессор") return ClearThreshold(Metric.Cpu);
        if (target == "память" || target == "озу") return ClearThreshold(Metric.Memory);
        if (target == "диск" || target == "диски") return ClearThreshold(Metric.Disk);
        if (target == "всё" || target == "все") return ClearAll();
        return "Не понял, что отменить. Пример: монитор отмена цп";
    }

    string ClearThreshold(Metric metric)
    {
        int old = GetThreshold(metric);
        if (old == 0) return "Порог " + ThresholdGenitive(metric) + " не задан.";
        SetThresholdValue(metric, 0);
        ResetLatch(metric);
        if (!TrySave())
        {
            SetThresholdValue(metric, old);
            return "Не удалось сохранить настройки мониторинга.";
        }
        return "Порог " + ThresholdGenitive(metric) + " отменён.";
    }

    string ClearAll()
    {
        if (cpuThreshold == 0 && memoryThreshold == 0 && diskThreshold == 0 && watches.Count == 0) return "Наблюдений нет.";
        int oldCpu = cpuThreshold, oldMemory = memoryThreshold, oldDisk = diskThreshold;
        var oldWatches = new List<Watch>(watches);
        cpuThreshold = memoryThreshold = diskThreshold = 0;
        watches.Clear();
        ResetLatch(Metric.Cpu); ResetLatch(Metric.Memory); ResetLatch(Metric.Disk);
        if (!TrySave())
        {
            cpuThreshold = oldCpu; memoryThreshold = oldMemory; diskThreshold = oldDisk;
            watches.AddRange(oldWatches);
            return "Не удалось сохранить настройки мониторинга.";
        }
        return "Все наблюдения отменены.";
    }

    string HandleWatch(string raw)
    {
        string trimmed = raw == null ? "" : raw.Trim();
        if (trimmed.Length == 0) return "Укажите имя процесса: следи за процессом chrome";
        string name = NormalizeProcessName(trimmed);
        if (name == null) return "Недопустимое имя процесса.";
        Watch existing = FindWatch(name);
        if (existing != null) return "Уже слежу за процессом " + existing.Name + ".";
        var w = new Watch { Name = name, Armed = false };
        watches.Add(w);
        if (!TrySave())
        {
            watches.Remove(w);
            return "Не удалось сохранить настройки мониторинга.";
        }
        return "Слежу за процессом " + name + ". Сообщу о завершении.";
    }

    string HandleUnwatch(string raw)
    {
        string trimmed = raw == null ? "" : raw.Trim();
        if (trimmed.Length == 0) return "Укажите имя процесса: не следи за процессом chrome";
        string name = NormalizeProcessName(trimmed);
        if (name == null) return "Недопустимое имя процесса.";
        Watch existing = FindWatch(name);
        if (existing == null) return "Процесс " + name + " не отслеживается.";
        watches.Remove(existing);
        if (!TrySave())
        {
            watches.Add(existing);
            return "Не удалось сохранить настройки мониторинга.";
        }
        return "Больше не слежу за процессом " + existing.Name + ".";
    }

    string ListText()
    {
        var lines = new List<string>();
        lines.Add(enabled ? "Мониторинг: включён" : "Мониторинг: выключен");
        if (cpuThreshold == 0 && memoryThreshold == 0 && diskThreshold == 0) lines.Add("Пороги: нет");
        else
        {
            if (cpuThreshold > 0) lines.Add("Порог ЦП: " + cpuThreshold + "%");
            if (memoryThreshold > 0) lines.Add("Порог памяти: " + memoryThreshold + "%");
            if (diskThreshold > 0) lines.Add("Порог диска: " + diskThreshold + "%");
        }
        if (watches.Count == 0) lines.Add("Процессы: нет");
        else
        {
            var names = new List<string>();
            foreach (Watch w in watches) names.Add(w.Name);
            lines.Add("Процессы: " + string.Join(", ", names));
        }
        if (lastAlertAt.HasValue) lines.Add("Последнее событие: " + lastAlertAt.Value.ToString("HH:mm", CultureInfo.InvariantCulture));
        return string.Join("\n", lines);
    }

    void TickThresholds(DateTime now)
    {
        if (!enabled) return;
        if (cpuThreshold == 0 && memoryThreshold == 0 && diskThreshold == 0) return;
        Sample s = ReadSample();
        if (s == null) return;
        if (cpuThreshold > 0 && s.CpuPercent.HasValue)
        {
            double value = s.CpuPercent.Value;
            if (!double.IsNaN(value) && !double.IsInfinity(value))
            {
                if (value >= cpuThreshold)
                {
                    if (!cpuAlerted) { cpuAlerted = true; Raise("ЦП: " + PercentText(value) + " (порог " + cpuThreshold + "%).", now); }
                }
                else cpuAlerted = false;
            }
        }
        if (memoryThreshold > 0)
        {
            double value = s.MemoryPercent ?? double.NaN;
            if (!double.IsNaN(value) && !double.IsInfinity(value))
            {
                if (value >= memoryThreshold)
                {
                    if (!memoryAlerted) { memoryAlerted = true; Raise("Память: " + PercentText(value) + " (порог " + memoryThreshold + "%).", now); }
                }
                else memoryAlerted = false;
            }
        }
        if (diskThreshold > 0 && s.Disks != null)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DiskSample d in s.Disks)
            {
                if (d == null || string.IsNullOrEmpty(d.Name)) continue;
                seen.Add(d.Name);
                if (!d.UsedPercent.HasValue) continue;
                double value = d.UsedPercent.Value;
                if (double.IsNaN(value) || double.IsInfinity(value)) continue;
                if (value >= diskThreshold)
                {
                    if (diskAlerted.Add(d.Name)) Raise("Диск " + DiskLabel(d.Name) + " " + PercentText(value) + " (порог " + diskThreshold + "%).", now);
                }
                else diskAlerted.Remove(d.Name);
            }
            diskAlerted.RemoveWhere(name => !seen.Contains(name));
        }
    }

    void TickWatches(DateTime now, HashSet<string> running)
    {
        if (watches.Count == 0) return;
        bool changed = false;
        for (int i = watches.Count - 1; i >= 0; i--)
        {
            Watch w = watches[i];
            if (IsRunning(running, w.Name))
            {
                if (!w.Armed) { w.Armed = true; changed = true; }
            }
            else if (w.Armed)
            {
                string name = w.Name;
                watches.RemoveAt(i);
                changed = true;
                Raise("Процесс " + name + " завершён.", now);
            }
        }
        if (changed) TrySave();
    }

    void Raise(string message, DateTime now)
    {
        lastAlertAt = now;
        try { notify?.Invoke(message); } catch { }
    }

    Sample ReadSample()
    {
        try { return sampler != null ? sampler() : null; }
        catch { return null; }
    }

    static bool IsRunning(HashSet<string> running, string name)
    {
        if (running == null) return false;
        if (running.Contains(name)) return true;
        foreach (string item in running)
            if (string.Equals(item, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    Watch FindWatch(string name)
    {
        foreach (Watch w in watches)
            if (string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase)) return w;
        return null;
    }

    static string NormalizeProcessName(string raw)
    {
        if (raw == null) return null;
        string s = raw.Trim();
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 4).Trim();
        if (s.Length == 0 || s.Length > 100 || s == "." || s == "..") return null;
        foreach (char c in s)
            if (char.IsControl(c) || c == '\\' || c == '/' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|') return null;
        return s;
    }

    static bool TryParseThreshold(string raw, out int value)
    {
        value = 0;
        if (raw == null) return false;
        string s = raw.Trim().Trim('?', '!', '.').Trim();
        if (s.EndsWith("%", StringComparison.Ordinal)) s = s.Substring(0, s.Length - 1).Trim();
        if (s.Length == 0) return false;
        foreach (char c in s) if (c < '0' || c > '9') return false;
        if (!int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value)) return false;
        return value >= 1 && value <= 100;
    }

    static bool HasPrefix(string text, string prefix)
    {
        if (text.Length < prefix.Length || !text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        if (text.Length == prefix.Length) return true;
        char c = text[prefix.Length];
        return char.IsWhiteSpace(c) || c == '?' || c == '!' || c == '.' || c == ':' || c == ',';
    }

    static string Rest(string text, string prefix)
    {
        if (text.Length <= prefix.Length) return "";
        return text.Substring(prefix.Length).Trim().TrimStart(':', ',', '?', '!').Trim();
    }

    static int IndexOfWhitespace(string text)
    {
        for (int i = 0; i < text.Length; i++) if (char.IsWhiteSpace(text[i])) return i;
        return -1;
    }

    static string FormatCpu(Sample s)
    {
        return s.CpuPercent.HasValue ? "ЦП: " + PercentText(s.CpuPercent.Value) : "ЦП: датчик недоступен";
    }

    static string FormatMemory(Sample s)
    {
        if (!s.MemoryPercent.HasValue) return "Память: датчик недоступен";
        string text = "Память: " + PercentText(s.MemoryPercent.Value);
        if (s.MemoryTotalMb.HasValue && s.MemoryTotalMb.Value > 0)
        {
            double used = s.MemoryUsedMb ?? (s.MemoryTotalMb.Value * s.MemoryPercent.Value / 100.0);
            double free = Math.Max(0, s.MemoryTotalMb.Value - used);
            text += " (свободно " + GbText(free / 1024.0) + " из " + GbText(s.MemoryTotalMb.Value / 1024.0) + " ГБ)";
        }
        return text;
    }

    static string FormatDisks(Sample s)
    {
        if (s.Disks == null) return "Диски: датчик недоступен";
        if (s.Disks.Length == 0) return "Диски: не найдены";
        var parts = new List<string>();
        foreach (DiskSample d in s.Disks)
        {
            if (d == null || string.IsNullOrEmpty(d.Name)) continue;
            string part = DiskLabel(d.Name) + " ";
            if (!d.UsedPercent.HasValue) part += "нет данных";
            else
            {
                part += PercentText(d.UsedPercent.Value);
                if (d.FreeGb.HasValue && d.TotalGb.HasValue)
                    part += " (свободно " + GbText(d.FreeGb.Value) + " из " + GbText(d.TotalGb.Value) + " ГБ)";
            }
            parts.Add(part);
        }
        return parts.Count == 0 ? "Диски: нет данных" : "Диски: " + string.Join("; ", parts);
    }

    static string DiskLabel(string name)
    {
        string trimmed = name.TrimEnd('\\');
        return trimmed.EndsWith(":", StringComparison.Ordinal) ? trimmed : trimmed + ":";
    }

    static string PercentText(double value)
    {
        double v = double.IsNaN(value) || double.IsInfinity(value) ? 0 : Math.Max(0, Math.Min(100, value));
        return ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture) + "%";
    }

    static string GbText(double value)
    {
        return value.ToString("0.0", CultureInfo.InvariantCulture);
    }

    static string ExampleFor(Metric metric)
    {
        if (metric == Metric.Cpu) return "монитор цп 85";
        if (metric == Metric.Memory) return "монитор память 90";
        return "монитор диск 90";
    }

    static string ThresholdGenitive(Metric metric)
    {
        if (metric == Metric.Cpu) return "ЦП";
        if (metric == Metric.Memory) return "памяти";
        return "диска";
    }

    int GetThreshold(Metric metric)
    {
        if (metric == Metric.Cpu) return cpuThreshold;
        if (metric == Metric.Memory) return memoryThreshold;
        return diskThreshold;
    }

    void SetThresholdValue(Metric metric, int value)
    {
        if (metric == Metric.Cpu) cpuThreshold = value;
        else if (metric == Metric.Memory) memoryThreshold = value;
        else diskThreshold = value;
    }

    void ResetLatch(Metric metric)
    {
        if (metric == Metric.Cpu) cpuAlerted = false;
        else if (metric == Metric.Memory) memoryAlerted = false;
        else diskAlerted.Clear();
    }

    void Load()
    {
        if (statePath == null) return;
        try
        {
            if (!File.Exists(statePath)) return;
            string text = File.ReadAllText(statePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) return;
            PersistedState state = new JavaScriptSerializer().Deserialize<PersistedState>(text);
            if (state == null) return;
            enabled = state.enabled;
            cpuThreshold = state.enabled ? ValidThreshold(state.cpu) : 0;
            memoryThreshold = state.enabled ? ValidThreshold(state.memory) : 0;
            diskThreshold = state.enabled ? ValidThreshold(state.disk) : 0;
            watches.Clear();
            if (state.watches != null)
            {
                foreach (PersistedWatch item in state.watches)
                {
                    if (item == null) continue;
                    string name = NormalizeProcessName(item.name);
                    if (name == null || FindWatch(name) != null) continue;
                    watches.Add(new Watch { Name = name, Armed = item.armed });
                }
            }
        }
        catch
        {
            enabled = false;
            cpuThreshold = memoryThreshold = diskThreshold = 0;
            watches.Clear();
        }
    }

    bool TrySave()
    {
        if (statePath == null) return false;
        try
        {
            var state = new PersistedState
            {
                enabled = enabled,
                cpu = enabled ? cpuThreshold : 0,
                memory = enabled ? memoryThreshold : 0,
                disk = enabled ? diskThreshold : 0
            };
            foreach (Watch w in watches) state.watches.Add(new PersistedWatch { name = w.Name, armed = w.Armed });
            File.WriteAllText(statePath, new JavaScriptSerializer().Serialize(state), new UTF8Encoding(false));
            return true;
        }
        catch { return false; }
    }

    static int ValidThreshold(int value)
    {
        return value >= 1 && value <= 100 ? value : 0;
    }

    static class SystemProbe
    {
        [StructLayout(LayoutKind.Sequential)]
        struct FileTime
        {
            public uint Low;
            public uint High;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

        static readonly object gate = new object();
        static ulong prevIdle, prevTotal;
        static bool hasPrev;

        public static Sample Read()
        {
            var s = new Sample { Disks = new DiskSample[0] };
            try { s.CpuPercent = ReadCpu(); } catch { s.CpuPercent = null; }
            try { ReadMemory(s); } catch { s.MemoryPercent = null; s.MemoryUsedMb = null; s.MemoryTotalMb = null; }
            try { s.Disks = ReadDisks(); } catch { s.Disks = null; }
            return s;
        }

        static double? ReadCpu()
        {
            FileTime idle, kernel, user;
            if (!GetSystemTimes(out idle, out kernel, out user)) return null;
            ulong idleNow = ToUlong(idle), totalNow = ToUlong(kernel) + ToUlong(user);
            lock (gate)
            {
                if (!hasPrev || totalNow <= prevTotal || idleNow < prevIdle)
                {
                    prevIdle = idleNow; prevTotal = totalNow; hasPrev = true;
                    return null;
                }
                ulong idleDelta = idleNow - prevIdle, totalDelta = totalNow - prevTotal;
                prevIdle = idleNow; prevTotal = totalNow;
                if (totalDelta == 0) return null;
                double used = 100.0 * (double)(totalDelta - Math.Min(idleDelta, totalDelta)) / totalDelta;
                return Math.Max(0, Math.Min(100, used));
            }
        }

        static void ReadMemory(Sample s)
        {
            var m = new MemoryStatusEx { Length = (uint)Marshal.SizeOf(typeof(MemoryStatusEx)) };
            if (!GlobalMemoryStatusEx(ref m) || m.TotalPhys == 0)
            {
                s.MemoryPercent = null; s.MemoryUsedMb = null; s.MemoryTotalMb = null;
                return;
            }
            ulong used = m.TotalPhys > m.AvailPhys ? m.TotalPhys - m.AvailPhys : 0;
            s.MemoryPercent = 100.0 * used / m.TotalPhys;
            s.MemoryUsedMb = used / 1048576.0;
            s.MemoryTotalMb = m.TotalPhys / 1048576.0;
        }

        static DiskSample[] ReadDisks()
        {
            var list = new List<DiskSample>();
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    double total = drive.TotalSize / 1073741824.0;
                    if (total <= 0) continue;
                    double free = drive.TotalFreeSpace / 1073741824.0;
                    list.Add(new DiskSample
                    {
                        Name = drive.Name.TrimEnd('\\'),
                        TotalGb = total,
                        FreeGb = free,
                        UsedPercent = 100.0 * (total - free) / total
                    });
                }
                catch { }
            }
            return list.ToArray();
        }

        static ulong ToUlong(FileTime ft)
        {
            return ((ulong)ft.High << 32) | ft.Low;
        }
    }
}
