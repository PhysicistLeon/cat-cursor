using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static class CompanionTests
{
    // Separate from --logictest: these checks never open a browser, launch registered apps or inspect live user history.
    internal static bool Run(string output)
    {
        Directory.CreateDirectory(output);
        string log = Path.Combine(output, "companion.log");
        File.WriteAllText(log, "");
        void Pass(string s) => File.AppendAllText(log, "PASS " + s + Environment.NewLine);
        void Check(bool result, string name) { if (!result) throw new Exception(name); Pass(name); }
        try {
            Check(LocalEndpoint.Allowed("http://127.0.0.1:8080/v1") && LocalEndpoint.Allowed("http://[::1]:9000") && LocalEndpoint.Allowed("http://192.168.1.70:8080/v1") && LocalEndpoint.Allowed("http://10.0.0.2/v1") && LocalEndpoint.Allowed("http://172.16.1.2/v1") && !LocalEndpoint.Allowed("http://8.8.8.8/v1") && !LocalEndpoint.Allowed("http://172.32.1.2/v1") && !LocalEndpoint.Allowed("http://192.168.1.70.example.org/v1") && !LocalEndpoint.Allowed("https://localhost@outside.test") && !LocalEndpoint.Allowed("http://127.0.0.1.example.org/v1"), "local and private LAN endpoints only");
            var path = Directory.CreateDirectory(Path.Combine(output, Guid.NewGuid().ToString("N"))).FullName;
            Companion New() => new Companion(path, _ => false, _ => { throw new Exception("no unsolicited output"); }, () => true);
            var subject = New();
            var args = new System.Collections.Generic.Dictionary<string,object> { ["level"]=20 };
            var step = new System.Collections.Generic.Dictionary<string,object> { ["tool"]="windows.setVolume", ["args"]=args };
            var desk = new DesktopActions(path,prompt=>true);
            Check(desk.Authorize("am.sound",step), "consent to exact step without execution");
            desk = new DesktopActions(path,prompt=>false);
            Check(desk.Authorize("am.sound",step) && !desk.Authorize("pm.sound",step), "consent binds step id");
            args["level"]=80;
            Check(!desk.Authorize("am.sound",step) && desk.Handle("система громкость 80") == "Отменено.", "changed parameter needs consent");
            Check(subject.Features.Count == 7 && subject.Handle("напомни через 5 минут демонстрация").Contains("не выполнена"), "features disabled initially");
            subject.Set("time", true); subject.Set("notes",true);
            Check(subject.Handle("напомни через 5 минут демонстрация") != null && New().Handle("напомни список").Contains("демонстрация"), "chat to persisted reminder");
            Check(subject.Handle("запомни: тестовый секрет") != null && subject.Handle("покажи заметки").Contains("тестовый секрет"), "note created");
            Check(subject.Handle("забудь заметку 1") != null && subject.Handle("покажи заметки").Contains("тестовый секрет"), "denied forget preserves note");
            Check(!subject.Journal.Contains("секрет") && !subject.Journal.Contains("демонстрация"), "no request bodies in log");
            Check(subject.Advisory("подбери команду сделать перерыв",out string mode,out string draft) && mode == "draft" && draft.Contains(Reminders.Help) && !draft.Contains(SafeFiles.Help), "only enabled catalog in draft");
            Check(subject.Handle("привет") == null && subject.Handle("{\"tool\":\"apps.launch\"}") == null, "no action from JSON or unrelated chat");
            subject.Set("pause",true);
            Check(New().Paused && subject.Handle("напомни список","time").Contains("паузе"), "pause persists");
            subject.Set("pause",false); subject.Set("notes",false);
            Check(!New().Enabled("notes"), "permission revoked");
            AppDiscovery.Check(path); Pass("app discovery: multi-day, restart and dedup");
            Render(subject,Path.Combine(output,"panel.png")); Pass("panel rendering");
            Reminders.SelfTest(); Pass("Reminders");
            HealthWatch.SelfTest(); Pass("HealthWatch");
            PetMemory.SelfTest(); Pass("PetMemory");
            AppPairs.SelfTest(); Pass("AppPairs");
            NeoReader.SelfTest(); Pass("NeoReader");
            SafeFiles.SelfTest(); Pass("SafeFiles");
            return true;
        } catch (Exception e) { File.AppendAllText(log,e.ToString()); return false; }
    }

    static void Render(Companion subject,string path)
    {
        var panel = new CompanionPanel(subject);
        var root = (FrameworkElement)panel.Content;
        var size = new Size(860,580);
        root.Measure(size); root.Arrange(new Rect(size)); root.UpdateLayout();
        var image = new RenderTargetBitmap(860,580,96,96,PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var draw = background.RenderOpen()) draw.DrawRectangle(panel.Background,null,new Rect(size));
        image.Render(background); image.Render(root);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
        using (var stream = File.Create(path)) png.Save(stream);
        panel.Close();
    }
}
