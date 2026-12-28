using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

/// Synthetic checks for AppPairs: no real GUI, no real process launches, no user data.
static class AppPairsTests
{
    sealed class Rig
    {
        public AppPairs Module;
        public readonly List<string> Notes = new List<string>();
        public readonly List<string> Confirms = new List<string>();
        public readonly Queue<bool> Answers = new Queue<bool>();
        public readonly List<string> Launches = new List<string>();
        public readonly List<string> Arranges = new List<string>();
        public readonly List<string> Focuses = new List<string>();
        public Func<string> Pick;
        public string LaunchError;
        public string ArrangeResult;
        public bool FocusResult = true;
    }

    static readonly object Gate = new object();
    static readonly List<string> Failures = new List<string>();
    static int passed, total, counter;
    static string root;

    public static void SelfTest()
    {
        string note;
        if (!Run(out note)) throw new InvalidOperationException("AppPairs tests failed: " + note);
    }

    public static bool Run(out string note)
    {
        lock (Gate)
        {
            passed = 0; total = 0; counter = 0;
            Failures.Clear();
            root = Path.Combine(Path.GetTempPath(), "CatCursorAppPairsTests-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                TestUnrelatedAndHelp();
                TestRegistrationAndIdentity();
                TestRuleLaunchAndCycle();
                TestLearningMultiDay();
                TestLearningDenialAndDismiss();
                TestRevocation();
                TestWorkspacesAndArrange();
            }
            catch (Exception e) when (!(e is OutOfMemoryException))
            {
                Failures.Add("unexpected exception: " + e.GetType().Name + ": " + e.Message);
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
            note = passed + "/" + total + " passed" + (Failures.Count > 0 ? "; failed: " + string.Join(" | ", Failures) : "");
            return Failures.Count == 0 && total > 0;
        }
    }

    static void Check(string name, bool ok, string detail = "")
    {
        total++;
        if (ok) { passed++; return; }
        Failures.Add(name + (string.IsNullOrEmpty(detail) ? "" : " [" + detail + "]"));
    }

    static string NewData(string label)
    {
        string dir = Path.Combine(root, "data-" + (++counter).ToString() + "-" + label);
        Directory.CreateDirectory(dir);
        return dir;
    }

    static string NewExeDir(string label)
    {
        string dir = Path.Combine(root, "exe-" + (++counter).ToString() + "-" + label);
        Directory.CreateDirectory(dir);
        return dir;
    }

    static string MakeExe(string dir, string fileName, string content = null)
    {
        string path = Path.Combine(dir, fileName);
        File.WriteAllText(path, content ?? ("MZ-" + fileName + "-" + Guid.NewGuid().ToString("N")), new UTF8Encoding(false));
        return Path.GetFullPath(path);
    }

    static Rig Create(string data)
    {
        var rig = new Rig();
        rig.Module = new AppPairs(data,
            text => rig.Notes.Add(text),
            question =>
            {
                rig.Confirms.Add(question);
                return rig.Answers.Count > 0 && rig.Answers.Dequeue();
            });
        rig.Module.MatchesProcess = entry => true;
        rig.Module.PickExecutable = () => rig.Pick != null ? rig.Pick() : null;
        rig.Module.StartProcess = path =>
        {
            if (rig.LaunchError != null) return rig.LaunchError;
            rig.Launches.Add(path);
            return null;
        };
        rig.Module.FocusWindow = process => { rig.Focuses.Add(process); return rig.FocusResult; };
        rig.Module.ArrangeWindows = processes => { rig.Arranges.Add(string.Join("+", processes)); return rig.ArrangeResult; };
        return rig;
    }

    static string TryRegister(Rig rig, string path, bool answer)
    {
        rig.Pick = () => path;
        rig.Answers.Enqueue(answer);
        return rig.Module.Handle("приложения добавить");
    }

    static string Register(Rig rig, string path)
    {
        string response = TryRegister(rig, path, true);
        Check("register " + Path.GetFileName(path), response != null && response.Contains("добавлена"), response);
        return response ?? "";
    }

    static bool PathsEqual(string left, string right)
    {
        return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
    }

    static string Sha256Hex(string path)
    {
        using (var sha = SHA256.Create())
        using (var stream = File.OpenRead(path))
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
    }

    static void SimulatePairDay(AppPairs module, DateTime start, string first, string second)
    {
        module.Tick(start, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        module.Tick(start.AddSeconds(5), new HashSet<string>(new[] { first }, StringComparer.OrdinalIgnoreCase));
        module.Tick(start.AddSeconds(15), new HashSet<string>(new[] { first, second }, StringComparer.OrdinalIgnoreCase));
        module.Tick(start.AddMinutes(5), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    static void TestUnrelatedAndHelp()
    {
        Rig rig = Create(NewData("help"));
        Check("null text ignored", rig.Module.Handle(null) == null);
        Check("blank text ignored", rig.Module.Handle("   ") == null);
        Check("greeting ignored", rig.Module.Handle("привет, как дела?") == null);
        Check("unrelated app question ignored", rig.Module.Handle("приложения для работы") == null);
        Check("plain open ignored", rig.Module.Handle("открой калькулятор") == null);
        Check("bare prefix ignored", rig.Module.Handle("приложения") == null);
        string help = rig.Module.Handle("приложения помощь");
        Check("help returned", help == AppPairs.Help && help.Contains("\n"), help);
        Check("help lists add", help.Contains("приложения добавить"));
        Check("help lists open", help.Contains("приложения открой"));
        Check("help lists rule", help.Contains("приложения правило"));
        Check("help lists workspace", help.Contains("пространство"));
        Check("help lists revoke rule", help.Contains("удали правило"));
        Check("help lists natural rule", help.Contains("когда запускаю"));
        Check("unrelated asks no confirm", rig.Confirms.Count == 0);
    }

    static void TestRegistrationAndIdentity()
    {
        string data = NewData("register");
        string d1 = NewExeDir("alpha1");
        string d2 = NewExeDir("alpha2");
        string alpha = MakeExe(d1, "Alpha.exe");
        string beta = MakeExe(d1, "Beta.exe");
        string gamma = MakeExe(d1, "Gamma.exe");
        string otherAlpha = MakeExe(d2, "Alpha.exe");
        string cmd = MakeExe(d1, "cmd.exe");
        string node = MakeExe(d1, "node.exe");
        string text = MakeExe(d1, "notes.txt");
        Rig rig = Create(data);

        rig.Pick = () => text;
        int confirms = rig.Confirms.Count;
        string r = rig.Module.Handle("приложения добавить");
        Check("non-exe rejected", r != null && r.Contains(".exe"), r);
        Check("non-exe asks no confirm", rig.Confirms.Count == confirms);
        Check("non-exe not registered", rig.Module.Handle("приложения список").Contains("приложений нет"));

        rig.Pick = () => cmd;
        r = rig.Module.Handle("приложения добавить");
        Check("cmd interpreter rejected", r != null && r.Contains("Интерпретатор"), r);
        Check("cmd asks no confirm", rig.Confirms.Count == confirms);
        rig.Pick = () => node;
        r = rig.Module.Handle("приложения добавить");
        Check("node interpreter rejected", r != null && r.Contains("Интерпретатор"), r);

        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrEmpty(win))
        {
            rig.Pick = () => Path.Combine(win, "System32", "notepad.exe");
            r = rig.Module.Handle("приложения добавить");
            Check("system folder rejected", r != null && r.Contains("Системные"), r);
            Check("system folder asks no confirm", rig.Confirms.Count == confirms);
        }

        rig.Pick = () => Path.Combine(d1, "missing.exe");
        r = rig.Module.Handle("приложения добавить");
        Check("missing file rejected", r != null && r.Contains("не найден"), r);

        rig.Pick = null;
        r = rig.Module.Handle("приложения добавить");
        Check("picker cancel handled", r != null && r.Contains("отмен"), r);

        confirms = rig.Confirms.Count;
        r = TryRegister(rig, beta, false);
        Check("add denial response", r != null && r.Contains("отмен"), r);
        Check("add denial asks confirm", rig.Confirms.Count == confirms + 1);
        Check("add denial confirm shows path", rig.Confirms[confirms].Contains(Path.GetFullPath(beta)), rig.Confirms[confirms]);
        Check("add denial keeps list empty", rig.Module.Handle("приложения список").Contains("приложений нет"));

        confirms = rig.Confirms.Count;
        r = Register(rig, alpha);
        Check("add alpha response", r.Contains("alpha") && r.Contains(Path.GetFullPath(alpha)), r);
        Check("add alpha asks confirm", rig.Confirms.Count == confirms + 1);
        Check("add confirm shows exact path", rig.Confirms[confirms].Contains(Path.GetFullPath(alpha)), rig.Confirms[confirms]);
        Check("add confirm shows full hash", rig.Confirms[confirms].Contains(Sha256Hex(alpha)), rig.Confirms[confirms]);
        Check("add confirm shows alias", rig.Confirms[confirms].Contains("alpha"), rig.Confirms[confirms]);

        confirms = rig.Confirms.Count;
        rig.Pick = () => alpha;
        r = rig.Module.Handle("приложения добавить");
        Check("duplicate path rejected", r != null && r.Contains("Уже добавлено"), r);
        Check("duplicate path asks no confirm", rig.Confirms.Count == confirms);

        rig.Pick = () => otherAlpha;
        r = rig.Module.Handle("приложения добавить");
        Check("same basename different path rejected", r != null && r.Contains("именем процесса"), r);
        Check("same basename asks no confirm", rig.Confirms.Count == confirms);

        Register(rig, beta);
        Register(rig, gamma);

        r = rig.Module.Handle("приложения переименовать alpha в альфа");
        Check("rename works", r != null && r.Contains("альфа"), r);
        r = rig.Module.Handle("приложения переименовать alpha в beta");
        Check("old alias gone", r != null && r.Contains("Нет доверенного"), r);
        r = rig.Module.Handle("приложения переименовать альфа в beta");
        Check("rename to busy alias rejected", r != null && r.Contains("занято"), r);
        r = rig.Module.Handle("приложения переименовать альфа в a и b");
        Check("rename to invalid alias rejected", r != null && r.Contains("Недопустимое"), r);
        r = rig.Module.Handle("приложения переименовать альфа в alpha2");
        Check("rename to alias2 works", r != null && r.Contains("alpha2"), r);
        r = rig.Module.Handle("приложения переименовать alpha2 в alpha");
        Check("rename back works", r != null && r.Contains("alpha"), r);
        r = rig.Module.Handle("приложения переименовать alpha в gamma");
        Check("rename to existing alias rejected", r != null && r.Contains("занято"), r);
        r = rig.Module.Handle("приложения переименовать alpha в alpha");
        Check("rename same rejected", r != null && r.Contains("не изменилось"), r);

        string list = rig.Module.Handle("приложения список");
        Check("list shows all apps", list.Contains("alpha") && list.Contains("beta") && list.Contains("gamma") && list.Contains("Alpha.exe"), list);

        rig.Launches.Clear();
        r = rig.Module.Handle("приложения открой alpha");
        Check("open trusted launches path", r != null && r.Contains("Запущено") && rig.Launches.Count == 1 && PathsEqual(rig.Launches[0], alpha), r + " | " + string.Join(";", rig.Launches));
        rig.LaunchError = "отказано системой";
        r = rig.Module.Handle("приложения открой alpha");
        Check("launch failure reported", r != null && r.Contains("Не удалось запустить") && rig.Launches.Count == 1, r);
        rig.LaunchError = null;
        r = rig.Module.Handle("приложения открой unknown");
        Check("open untrusted rejected", r != null && r.Contains("Нет доверенного") && rig.Launches.Count == 1, r);

        rig.Launches.Clear();
        File.WriteAllText(gamma, "tampered-" + Guid.NewGuid().ToString("N"), new UTF8Encoding(false));
        r = rig.Module.Handle("приложения открой gamma");
        Check("tampered file launch denied", r != null && r.Contains("SHA-256") && rig.Launches.Count == 0, r);

        string[] files = Directory.GetFiles(data);
        Check("only own json file written", files.Length == 1 && Path.GetFileName(files[0]) == "app-pairs.json", string.Join(";", files));

        Rig reloaded = Create(data);
        string list2 = reloaded.Module.Handle("приложения список");
        Check("reload keeps apps", list2.Contains("alpha") && list2.Contains("beta") && list2.Contains("gamma"), list2);
        reloaded.Launches.Clear();
        r = reloaded.Module.Handle("приложения открой beta");
        Check("reload keeps launchable app", r != null && r.Contains("Запущено") && reloaded.Launches.Count == 1 && PathsEqual(reloaded.Launches[0], beta), r);
        r = reloaded.Module.Handle("приложения открой gamma");
        Check("reload still rejects tampered", r != null && r.Contains("SHA-256") && reloaded.Launches.Count == 1, r);
    }

    static void TestRuleLaunchAndCycle()
    {
        string data = NewData("rules");
        string dir = NewExeDir("rules");
        string alpha = MakeExe(dir, "Alpha.exe");
        string beta = MakeExe(dir, "Beta.exe");
        string gamma = MakeExe(dir, "Gamma.exe");
        string delta = MakeExe(dir, "Delta.exe");
        Rig rig = Create(data);
        Register(rig, alpha);
        Register(rig, beta);
        Register(rig, gamma);
        Register(rig, delta);

        int confirms = rig.Confirms.Count;
        rig.Answers.Enqueue(false);
        string r = rig.Module.Handle("приложения правило alpha и beta");
        Check("rule denial response", r != null && r.Contains("не создано"), r);
        Check("rule denial asks confirm", rig.Confirms.Count == confirms + 1);
        Check("rule denial stores nothing", rig.Module.Handle("приложения правила").Contains("нет"));

        rig.Answers.Enqueue(true);
        r = rig.Module.Handle("приложения правило alpha и beta");
        Check("rule created", r != null && r.Contains("Правило создано"), r);
        string rules = rig.Module.Handle("приложения правила");
        Check("rule listed", rules.Contains("«alpha» → «beta»"), rules);
        r = rig.Module.Handle("приложения правило alpha и beta");
        Check("duplicate rule dedup", r != null && r.Contains("уже есть"), r);

        confirms = rig.Confirms.Count;
        rig.Answers.Enqueue(true);
        r = rig.Module.Handle("приложения правило beta и alpha");
        Check("reverse cycle rejected", r != null && r.Contains("цикл"), r);
        Check("cycle rejection asks no confirm", rig.Confirms.Count == confirms);

        rig.Answers.Enqueue(true);
        r = rig.Module.Handle("приложения правило gamma и beta");
        Check("second trigger rule created", r != null && r.Contains("Правило создано"), r);

        rig.Answers.Enqueue(true);
        r = rig.Module.Handle("когда запускаю delta, запускай beta");
        Check("natural rule created", r != null && r.Contains("Правило создано") && r.Contains("delta") && r.Contains("beta"), r);
        Check("natural rule listed", rig.Module.Handle("приложения правила").Contains("«delta» → «beta»"));
        r = rig.Module.Handle("когда запускаю delta, запускай unknown");
        Check("natural rule unknown alias", r != null && r.Contains("Нет доверенного"), r);
        r = rig.Module.Handle("когда запускаю delta запускай beta");
        Check("natural rule malformed", r != null && r.Contains("Формат"), r);

        DateTime t = new DateTime(2024, 3, 4, 10, 0, 0);
        rig.Module.Tick(t, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        rig.Module.Tick(t.AddSeconds(5), new HashSet<string>(new[] { "alpha", "gamma" }, StringComparer.OrdinalIgnoreCase));
        Check("rule launches target once dedup", rig.Launches.Count == 1 && PathsEqual(rig.Launches[0], beta), string.Join(";", rig.Launches));
        confirms = rig.Confirms.Count;
        rig.Module.Tick(t.AddSeconds(10), new HashSet<string>(new[] { "alpha", "gamma", "beta" }, StringComparer.OrdinalIgnoreCase));
        Check("self launch not relaunched", rig.Launches.Count == 1, string.Join(";", rig.Launches));
        Check("self launch not learned", rig.Confirms.Count == confirms);
        rig.Module.Tick(t.AddSeconds(20), new HashSet<string>(new[] { "alpha", "gamma", "beta" }, StringComparer.OrdinalIgnoreCase));
        Check("settled tick silent", rig.Launches.Count == 1 && rig.Confirms.Count == confirms);

        rig.Module.Tick(t.AddMinutes(1), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        rig.Module.Tick(t.AddMinutes(1).AddSeconds(5), new HashSet<string>(new[] { "beta" }, StringComparer.OrdinalIgnoreCase));
        Check("untriggered start does not launch", rig.Launches.Count == 1);

        rig.Module.Tick(t.AddMinutes(2), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        rig.Launches.Clear();
        rig.Notes.Clear();
        File.WriteAllText(beta, "tampered-" + Guid.NewGuid().ToString("N"), new UTF8Encoding(false));
        rig.Module.Tick(t.AddMinutes(2).AddSeconds(5), new HashSet<string>(new[] { "delta" }, StringComparer.OrdinalIgnoreCase));
        Check("tampered rule target not launched", rig.Launches.Count == 0);
        Check("tampered rule target notifies", rig.Notes.Any(n => n.Contains("SHA-256") || n.Contains("изменил")), string.Join(" | ", rig.Notes));

        Rig reloaded = Create(data);
        Check("rules persist reload", reloaded.Module.Handle("приложения правила").Contains("«alpha» → «beta»"));
    }

    static void TestLearningMultiDay()
    {
        string data = NewData("learn");
        string dir = NewExeDir("learn");
        string alpha = MakeExe(dir, "Alpha.exe");
        string beta = MakeExe(dir, "Beta.exe");
        Rig rig = Create(data);
        Register(rig, alpha);
        Register(rig, beta);
        int confirms = rig.Confirms.Count;
        DateTime day1 = new DateTime(2024, 4, 1, 9, 0, 0);
        SimulatePairDay(rig.Module, day1, "alpha", "beta");
        Check("one day makes no suggestion", rig.Confirms.Count == confirms);
        SimulatePairDay(rig.Module, day1.AddHours(2), "alpha", "beta");
        SimulatePairDay(rig.Module, day1.AddHours(4), "alpha", "beta");
        Check("same day pairs dedup", rig.Confirms.Count == confirms);
        SimulatePairDay(rig.Module, day1.AddDays(1), "alpha", "beta");
        Check("two days make no suggestion", rig.Confirms.Count == confirms);
        rig.Answers.Enqueue(true);
        SimulatePairDay(rig.Module, day1.AddDays(2), "alpha", "beta");
        Check("three days ask once", rig.Confirms.Count == confirms + 1);
        Check("suggestion names exact pair", rig.Confirms[confirms].Contains("«alpha»") && rig.Confirms[confirms].Contains("«beta»") && rig.Confirms[confirms].Contains("3 дн."), rig.Confirms[confirms]);
        Check("accepted suggestion notifies", rig.Notes.Any(n => n.Contains("Правило создано") && n.Contains("alpha") && n.Contains("beta")), string.Join(" | ", rig.Notes));
        Check("learned rule listed", rig.Module.Handle("приложения правила").Contains("«alpha» → «beta»"));

        Rig reloaded = Create(data);
        DateTime day4 = day1.AddDays(3);
        reloaded.Module.Tick(day4, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        reloaded.Module.Tick(day4.AddSeconds(5), new HashSet<string>(new[] { "alpha" }, StringComparer.OrdinalIgnoreCase));
        Check("reloaded rule launches", reloaded.Launches.Count == 1 && PathsEqual(reloaded.Launches[0], beta), string.Join(";", reloaded.Launches));
        reloaded.Module.Tick(day4.AddSeconds(10), new HashSet<string>(new[] { "alpha", "beta" }, StringComparer.OrdinalIgnoreCase));
        Check("reloaded self launch suppressed", reloaded.Launches.Count == 1);
        Check("reloaded does not ask again", reloaded.Confirms.Count == 0);

        string data2 = NewData("learnfocus");
        Rig focusRig = Create(data2);
        Register(focusRig, alpha);
        Register(focusRig, beta);
        int focusConfirms = focusRig.Confirms.Count;
        DateTime ft = new DateTime(2024, 5, 1, 8, 0, 0);
        focusRig.Module.Tick(ft, new HashSet<string>(new[] { "alpha", "beta" }, StringComparer.OrdinalIgnoreCase));
        for (int i = 0; i < 4; i++)
        {
            focusRig.Module.Tick(ft.AddDays(i), new HashSet<string>(new[] { "alpha", "beta" }, StringComparer.OrdinalIgnoreCase));
            focusRig.Module.Handle("приложения фокус alpha");
            focusRig.Module.Handle("приложения фокус beta");
        }
        Check("focus causes no suggestion", focusRig.Confirms.Count == focusConfirms);
        Check("focus creates no rule", focusRig.Module.Handle("приложения правила").Contains("нет"));
        Check("focus called", focusRig.Focuses.Count >= 8, focusRig.Focuses.Count.ToString());
    }

    static void TestLearningDenialAndDismiss()
    {
        string data = NewData("deny");
        string dir = NewExeDir("deny");
        string alpha = MakeExe(dir, "Alpha.exe");
        string beta = MakeExe(dir, "Beta.exe");
        string gamma = MakeExe(dir, "Gamma.exe");
        string delta = MakeExe(dir, "Delta.exe");
        string epsilon = MakeExe(dir, "Epsilon.exe");
        Rig rig = Create(data);
        Register(rig, alpha);
        Register(rig, beta);
        int confirms = rig.Confirms.Count;
        DateTime day1 = new DateTime(2024, 6, 1, 9, 0, 0);
        SimulatePairDay(rig.Module, day1, "alpha", "beta");
        SimulatePairDay(rig.Module, day1.AddDays(1), "alpha", "beta");
        rig.Answers.Enqueue(false);
        SimulatePairDay(rig.Module, day1.AddDays(2), "alpha", "beta");
        Check("suggestion asked on day three", rig.Confirms.Count == confirms + 1);
        Check("denied suggestion creates no rule", rig.Module.Handle("приложения правила").Contains("нет"));
        Check("denied suggestion no creation notice", !rig.Notes.Any(n => n.Contains("Правило создано")));
        SimulatePairDay(rig.Module, day1.AddDays(3), "alpha", "beta");
        SimulatePairDay(rig.Module, day1.AddDays(4), "alpha", "beta");
        Check("denied suggestion asked only once", rig.Confirms.Count == confirms + 1);

        Register(rig, gamma);
        Register(rig, delta);
        confirms = rig.Confirms.Count;
        string r = rig.Module.Handle("приложения не предлагать gamma и delta");
        Check("dismiss command handled", r != null && r.Contains("Больше не буду"), r);
        for (int i = 0; i < 4; i++) SimulatePairDay(rig.Module, day1.AddDays(10 + i), "gamma", "delta");
        Check("dismissed pair never asks", rig.Confirms.Count == confirms);
        Check("dismissed pair creates no rule", !rig.Module.Handle("приложения правила").Contains("gamma» → «delta»"));

        Register(rig, epsilon);
        confirms = rig.Confirms.Count;
        rig.Answers.Enqueue(false);
        r = rig.Module.Handle("приложения правило alpha и epsilon");
        Check("explicit rule denial handled", r != null && r.Contains("не создано"), r);
        Check("explicit rule denial asks confirm", rig.Confirms.Count == confirms + 1);
        for (int i = 0; i < 4; i++) SimulatePairDay(rig.Module, day1.AddDays(20 + i), "alpha", "epsilon");
        Check("denied explicit pair not suggested", rig.Confirms.Count == confirms + 1);
        Check("denied explicit pair has no rule", !rig.Module.Handle("приложения правила").Contains("epsilon"));
    }

    static void TestRevocation()
    {
        string data = NewData("revoke");
        string dir = NewExeDir("revoke");
        string alpha = MakeExe(dir, "Alpha.exe");
        string beta = MakeExe(dir, "Beta.exe");
        Rig rig = Create(data);
        Register(rig, alpha);
        Register(rig, beta);
        rig.Answers.Enqueue(true);
        string r = rig.Module.Handle("приложения правило alpha и beta");
        Check("revoke setup rule", r != null && r.Contains("Правило создано"), r);
        DateTime t = new DateTime(2024, 7, 1, 10, 0, 0);
        rig.Module.Tick(t, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        rig.Module.Tick(t.AddSeconds(5), new HashSet<string>(new[] { "alpha" }, StringComparer.OrdinalIgnoreCase));
        Check("rule launches before revocation", rig.Launches.Count == 1 && PathsEqual(rig.Launches[0], beta));
        rig.Module.Tick(t.AddSeconds(10), new HashSet<string>(new[] { "alpha", "beta" }, StringComparer.OrdinalIgnoreCase));
        rig.Module.Tick(t.AddMinutes(1), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        rig.Launches.Clear();

        int confirms = rig.Confirms.Count;
        rig.Answers.Enqueue(false);
        r = rig.Module.Handle("приложения удали правило alpha и beta");
        Check("rule revoke denial handled", r != null && r.Contains("отмен"), r);
        Check("rule revoke denial confirms", rig.Confirms.Count == confirms + 1);
        Check("rule survives denial", rig.Module.Handle("приложения правила").Contains("«alpha» → «beta»"));
        rig.Module.Tick(t.AddMinutes(2), new HashSet<string>(new[] { "alpha" }, StringComparer.OrdinalIgnoreCase));
        Check("rule still launches after denial", rig.Launches.Count == 1 && PathsEqual(rig.Launches[0], beta));
        rig.Module.Tick(t.AddMinutes(3), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        rig.Launches.Clear();

        rig.Answers.Enqueue(true);
        r = rig.Module.Handle("приложения удали правило alpha и beta");
        Check("rule revoke approved handled", r != null && r.Contains("Правило удалено"), r);
        Check("revoked rule gone from list", rig.Module.Handle("приложения правила").Contains("нет"));
        rig.Module.Tick(t.AddMinutes(4), new HashSet<string>(new[] { "alpha" }, StringComparer.OrdinalIgnoreCase));
        Check("revoked rule does not launch", rig.Launches.Count == 0);
        rig.Module.Tick(t.AddMinutes(5), new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        confirms = rig.Confirms.Count;
        DateTime day = new DateTime(2024, 7, 10, 9, 0, 0);
        for (int i = 0; i < 4; i++) SimulatePairDay(rig.Module, day.AddDays(i), "alpha", "beta");
        Check("revoked rule not re-asked", rig.Confirms.Count == confirms);
        Check("revoked rule not recreated", rig.Module.Handle("приложения правила").Contains("нет"));

        rig.Answers.Enqueue(true);
        r = rig.Module.Handle("приложения правило alpha и beta");
        Check("rule recreated for app revoke", r != null && r.Contains("Правило создано"), r);
        confirms = rig.Confirms.Count;
        rig.Answers.Enqueue(false);
        r = rig.Module.Handle("приложения удали beta");
        Check("app revoke denial handled", r != null && r.Contains("отмен"), r);
        Check("app revoke denial confirms", rig.Confirms.Count == confirms + 1);
        Check("denied revoke keeps app", rig.Module.Handle("приложения список").Contains("beta"));
        Check("denied revoke keeps rule", rig.Module.Handle("приложения правила").Contains("«alpha» → «beta»"));
        rig.Answers.Enqueue(true);
        r = rig.Module.Handle("приложения удали beta");
        Check("app revoke approved handled", r != null && r.Contains("отозвано"), r);
        Check("revoked app removed from list", !rig.Module.Handle("приложения список").Contains("beta"));
        Check("app revoke removed rules", rig.Module.Handle("приложения правила").Contains("нет"));
        rig.Launches.Clear();
        r = rig.Module.Handle("приложения открой beta");
        Check("revoked app cannot open", r != null && r.Contains("Нет доверенного") && rig.Launches.Count == 0, r);
        rig.Module.Tick(day.AddDays(5), new HashSet<string>(new[] { "alpha" }, StringComparer.OrdinalIgnoreCase));
        Check("revoked app rule no longer launches", rig.Launches.Count == 0);
        rig.Module.Tick(day.AddDays(5).AddSeconds(10), new HashSet<string>(new[] { "alpha", "beta" }, StringComparer.OrdinalIgnoreCase));
        Check("revoked process ignored", rig.Launches.Count == 0);
    }

    static void TestWorkspacesAndArrange()
    {
        string data = NewData("workspace");
        string dir = NewExeDir("workspace");
        string alpha = MakeExe(dir, "Alpha.exe");
        string beta = MakeExe(dir, "Beta.exe");
        string gamma = MakeExe(dir, "Gamma.exe");
        Rig rig = Create(data);
        Register(rig, alpha);
        Register(rig, beta);
        Register(rig, gamma);

        string r = rig.Module.Handle("приложения пространство работа: alpha и beta");
        Check("workspace saved", r != null && r.Contains("сохранено") && r.Contains("работа"), r);
        string list = rig.Module.Handle("приложения пространства");
        Check("workspace listed", list.Contains("«работа»") && list.Contains("«alpha»") && list.Contains("«beta»"), list);
        r = rig.Module.Handle("приложения пространство пусто: unknown");
        Check("workspace untrusted rejected", r != null && r.Contains("Нет доверенного"), r);
        Check("rejected workspace not saved", !rig.Module.Handle("приложения пространства").Contains("пусто"));

        rig.Launches.Clear();
        rig.Arranges.Clear();
        r = rig.Module.Handle("приложения собери пространство работа");
        Check("workspace collected", r != null && r.Contains("собрано"), r);
        Check("workspace launched both", rig.Launches.Count == 2 && rig.Launches.Any(p => PathsEqual(p, alpha)) && rig.Launches.Any(p => PathsEqual(p, beta)), string.Join(";", rig.Launches));
        Check("workspace arranged", rig.Arranges.Count == 1 && rig.Arranges[0] == "alpha+beta", string.Join(";", rig.Arranges));

        DateTime t = new DateTime(2024, 8, 1, 12, 0, 0);
        rig.Module.Tick(t, new HashSet<string>(new[] { "alpha", "beta" }, StringComparer.OrdinalIgnoreCase));
        rig.Launches.Clear();
        rig.Arranges.Clear();
        r = rig.Module.Handle("приложения собери пространство работа");
        Check("running workspace not relaunched", r != null && r.Contains("собрано") && rig.Launches.Count == 0, r);
        Check("running workspace still arranged", rig.Arranges.Count == 1 && rig.Arranges[0] == "alpha+beta", string.Join(";", rig.Arranges));

        rig.Focuses.Clear();
        r = rig.Module.Handle("приложения открой alpha");
        Check("open running focuses", r != null && r.Contains("активировано") && rig.Focuses.Contains("alpha") && rig.Launches.Count == 0, r);

        rig.Module.Handle("приложения пространство комплект: alpha, beta и gamma");
        rig.Launches.Clear();
        rig.Arranges.Clear();
        r = rig.Module.Handle("приложения открой пространство комплект");
        Check("workspace launches missing only", r != null && rig.Launches.Count == 1 && PathsEqual(rig.Launches[0], gamma), r + " | " + string.Join(";", rig.Launches));
        Check("workspace all arranged", rig.Arranges.Count == 1 && rig.Arranges[0] == "alpha+beta+gamma", string.Join(";", rig.Arranges));

        rig.Arranges.Clear();
        rig.ArrangeResult = null;
        r = rig.Module.Handle("приложения рядом beta и alpha");
        Check("arrange command works", r != null && r.Contains("разложены") && rig.Arranges.Count == 1 && rig.Arranges[0] == "beta+alpha", r + " | " + string.Join(";", rig.Arranges));
        rig.ArrangeResult = "Окно не найдено: «beta».";
        r = rig.Module.Handle("приложения рядом alpha и beta");
        Check("arrange failure reported", r != null && r.Contains("Не удалось разложить"), r);
        rig.ArrangeResult = null;

        rig.Arranges.Clear();
        rig.ArrangeResult = "нет окон";
        r = rig.Module.Handle("приложения открой alpha и beta");
        Check("open pair defers arrange", r != null && r.Contains("Окна разложу"), r);
        rig.ArrangeResult = null;
        rig.Module.Tick(t.AddSeconds(5), new HashSet<string>(new[] { "alpha", "beta" }, StringComparer.OrdinalIgnoreCase));
        Check("deferred arrange retried", rig.Arranges.Count >= 2 && rig.Arranges.Last() == "alpha+beta", string.Join(";", rig.Arranges));

        r = rig.Module.Handle("приложения удали пространство работа");
        Check("workspace deleted", r != null && r.Contains("удалено"), r);
        Check("deleted workspace absent", !rig.Module.Handle("приложения пространства").Contains("работа"));
        r = rig.Module.Handle("приложения собери пространство работа");
        Check("missing workspace reported", r != null && r.Contains("Нет рабочего пространства"), r);

        int confirms = rig.Confirms.Count;
        rig.Answers.Enqueue(true);
        r = rig.Module.Handle("приложения удали gamma");
        Check("workspace app revoked", r != null && r.Contains("отозвано") && rig.Confirms.Count == confirms + 1, r);
        string spaces = rig.Module.Handle("приложения пространства");
        Check("revoked app removed from workspace", spaces.Contains("«комплект»") && !spaces.Contains("gamma") && spaces.Contains("«alpha»") && spaces.Contains("«beta»"), spaces);
    }
}
