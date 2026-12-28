using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

// Suggestions for apps that have not been granted launch permission. Names are never executable paths.
internal sealed class AppDiscovery
{
    delegate bool Callback(IntPtr window, IntPtr data);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool EnumWindows(Callback callback, IntPtr data);
    internal static HashSet<uint> VisibleProcesses()
    {
        var ids = new HashSet<uint>();
        EnumWindows((window,data) => {
            if (Native.IsWindowVisible(window)) {
                Native.GetWindowThreadProcessId(window,out uint pid);
                ids.Add(pid);
            }
            return true;
        }, IntPtr.Zero);
        return ids;
    }
    public sealed class Pair
    {
        public string First, Second;
        public List<DateTime> Days = new List<DateTime>();
        public bool Offered;
    }
    readonly JavaScriptSerializer json = new JavaScriptSerializer();
    readonly string file;
    readonly Action<string> notify;
    readonly Func<bool> canOffer;
    List<Pair> pairs = new List<Pair>();
    HashSet<string> previous;
    string last;
    DateTime lastStart;
    internal AppDiscovery(string folder, Action<string> report, Func<bool> allow)
    {
        file = Path.Combine(folder,"discovery.json"); notify = report; canOffer = allow;
        if (File.Exists(file)) {
            try { pairs = (json.Deserialize<List<Pair>>(File.ReadAllText(file)) ?? pairs)
                .Where(p => p?.Days != null && p.Days.Count > 0 && Valid(p.First) && Valid(p.Second)).Take(150).ToList(); }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
    }
    static bool Valid(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 80 && !name.Any(char.IsControl);
    internal void Reset() { previous = null; last = null; }
    internal void Observe(DateTime now, HashSet<string> visible, Func<string,bool> trusted)
    {
        var before = previous; previous = visible;
        if (before == null) return;
        var started = visible.Where(n => !before.Contains(n) && Valid(n)).Take(2).ToArray();
        if (started.Length == 0) return;
        // Concurrent starts have no reliable order. Never learn from an automatic launch.
        if (started.Length != 1) { last = null; return; }
        string first = last, second = started[0]; var elapsed = now - lastStart;
        last = second; lastStart = now;
        if (first == null || first == second || elapsed <= TimeSpan.Zero || elapsed > TimeSpan.FromMinutes(2) ||
            !visible.Contains(first) || (trusted(first) && trusted(second))) return;
        var pair = pairs.FirstOrDefault(p => p.First == first && p.Second == second);
        if (pair == null) { pair = new Pair { First=first, Second=second }; pairs.Add(pair); }
        pair.Days.RemoveAll(d => d < now.Date.AddDays(-29));
        if (pair.Offered || pair.Days.Contains(now.Date)) return;
        pair.Days.Add(now.Date);
        if (pair.Days.Count >= 3 && canOffer()) {
            pair.Offered = true;
            notify($"Замечаю, что после {first} открывается {second}. Хочешь запускать их вместе? Сначала добавь обе программы: «приложения добавить».");
        }
        pairs = pairs.Where(p => p.Days.Count != 0).OrderByDescending(p=>p.Days.Last()).Take(150).ToList();
        File.WriteAllText(file,json.Serialize(pairs));
    }
    internal static void Check(string folder)
    {
        int count = 0;
        for (int i=0; i<5; i++) {
            var d = new AppDiscovery(folder, s=>count++, ()=>true); var day = new DateTime(2026,1,1).AddDays(i);
            d.Observe(day,new HashSet<string>(), n=>false);
            d.Observe(day.AddSeconds(5),new HashSet<string>{"A"}, n=>false);
            d.Observe(day.AddSeconds(15),new HashSet<string>{"A","B"}, n=>false);
            if (count != (i < 2 ? 0 : 1)) throw new Exception("discovery day threshold / dedup");
        }
    }
}
