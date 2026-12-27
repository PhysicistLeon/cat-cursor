using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

// Only data files come from the catalog. Runtime versions and arguments are part of the app.
sealed class AiChoice
{
    public string name { get; set; }
    public string repo { get; set; }
    public string revision { get; set; }
    public string sha { get; set; }
    public string vision { get; set; }
    public string visionSha { get; set; }
    public string profileHint { get; set; } = "";
    public int minRam { get; set; }
    public int minGpu { get; set; }
    public int rank { get; set; }
    public long bytes { get; set; }
    public long visionBytes { get; set; }
    [ScriptIgnore] public bool Valid => Regex.IsMatch(name ?? "", @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]{0,99}\z") &&
        Regex.IsMatch(vision ?? "", @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]{0,99}\.gguf\z") &&
        Regex.IsMatch(repo ?? "", @"\A[\w-]+/[\w-][\w.-]+\z") && Regex.IsMatch(revision ?? "", @"\A[a-f0-9]{40}\z") &&
        (string.IsNullOrEmpty(profileHint) || profileHint == "guided" || profileHint == "standard" || profileHint == "freeform") &&
        new[] { sha, visionSha }.All(s => Regex.IsMatch(s ?? "", @"\A[a-f0-9]{64}\z")) &&
        bytes > 0 && bytes < 32000000000L && visionBytes > 0 && visionBytes < 4000000000L;
    [ScriptIgnore] public string Label => name + " · " + ((bytes + visionBytes) / 1e9).ToString("0.00") + " GB";
}

static class LocalAi
{
    internal static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cat Cursor", "AI");
    const string Catalog = "https://raw.githubusercontent.com/PhysicistLeon/cat-cursor/main/windows/models.json";
    const string Build = "b13735";
    static readonly string Cache = Path.Combine(Root, "catalog.json");
    internal static string Plugin => Path.Combine(Path.GetDirectoryName(Program.Exe), "plugins", "CatCursor.Assistant.exe");
    static string Engine(string backend) => Path.Combine(Root, Build + "-" + backend, "llama-server.exe");
    static string Weight(string hash) => Path.Combine(Root, hash + ".gguf");
    internal static volatile string Status;
    internal static volatile CancellationTokenSource Installing;
    [DllImport("kernel32.dll")] static extern bool GetPhysicallyInstalledSystemMemory(out ulong kb);
    static int VideoRam()
    {
        long best = 0;
        try
        {
            using (var cards = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                foreach (var id in cards.GetSubKeyNames().Where(k => Regex.IsMatch(k, "^[0-9]{4}$")))
                    using (var card = cards.OpenSubKey(id))
                        if (card?.GetValue("HardwareInformation.qwMemorySize") is long size) best = Math.Max(best, size);
        }
        catch (Exception) { /* Missing driver metadata: use conservative profile. */ }
        return (int)(best >> 30);
    }
    internal static AiChoice Pick(AiChoice[] list, int ram, int gpu) => list.Where(x => x.Valid && ram >= x.minRam && gpu >= x.minGpu).OrderByDescending(x => x.rank).FirstOrDefault();
    internal static AiChoice Recommend(bool refresh)
    {
        var json = new JavaScriptSerializer();
        AiChoice[] list;
        using (var r = new StreamReader(typeof(LocalAi).Assembly.GetManifestResourceStream("models.json"))) list = json.Deserialize<AiChoice[]>(r.ReadToEnd());
        try
        {
            if (refresh && File.GetLastWriteTimeUtc(Cache) < DateTime.UtcNow.AddDays(-7))
            {
                Directory.CreateDirectory(Root);
                var req = WebRequest.CreateHttp(Catalog); req.Timeout = req.ReadWriteTimeout = 8000;
                using (var response = req.GetResponse()) using (var reader = new StreamReader(response.GetResponseStream()))
                {
                    var buf = new char[65536]; int n = reader.ReadBlock(buf, 0, buf.Length);
                    string data = new string(buf, 0, n);
                    if (n < buf.Length && json.Deserialize<AiChoice[]>(data).All(x => x.Valid)) File.WriteAllText(Cache, data);
                }
            }
        }
        catch (Exception) { /* Offline or unpublished catalog: installed models still work. */ }
        try { if (File.Exists(Cache)) list = list.Concat(json.Deserialize<AiChoice[]>(File.ReadAllText(Cache))).ToArray(); } catch (Exception) { }
        return Pick(list, GetPhysicallyInstalledSystemMemory(out ulong kb) ? (int)(kb >> 20) : 0, VideoRam());
    }

    static void Fetch(string url, string target, string digest, long length, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (File.Exists(target) && (length == 0 || new FileInfo(target).Length == length) && Hash(target) == digest) return;
        string temp = target + ".part";
        if (length > 0 && new DriveInfo(Path.GetPathRoot(target)).AvailableFreeSpace + (File.Exists(temp) ? new FileInfo(temp).Length : 0) < length)
            throw new IOException(new System.ComponentModel.Win32Exception(112).Message);
        var req = WebRequest.CreateHttp(url); req.Timeout = req.ReadWriteTimeout = 60000;
        using (cancel.Register(req.Abort)) using (var res = req.GetResponse()) using (var input = res.GetResponseStream())
        using (var output = File.Create(temp))
        {
            var buffer = new byte[262144]; int count;
            while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancel.ThrowIfCancellationRequested(); output.Write(buffer, 0, count);
                if (output.Length > (length == 0 ? 1024L << 20 : length)) throw new InvalidDataException(url);
                Status = Path.GetFileName(url) + " · " + output.Length / 1000000 + " MB";
            }
        }
        if (Hash(temp) != digest) throw new InvalidDataException("SHA-256: " + Path.GetFileName(url));
        if (File.Exists(target)) File.Replace(temp, target, null); else File.Move(temp, target);
    }
    internal static string Hash(string path)
    {
        using (var h = SHA256.Create()) using (var f = File.OpenRead(path)) return BitConverter.ToString(h.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
    }
    internal static void Install(AiChoice item, CancellationToken cancel)
    {
        if (!item.Valid || !Environment.Is64BitOperatingSystem) throw new NotSupportedException();
        Directory.CreateDirectory(Root);
        string backend = VideoRam() >= 4 && File.Exists(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll")) ? "vulkan" : "cpu";
        string server = Engine(backend);
        if (!File.Exists(server))
        {
            string archive = "llama-" + Build + "-bin-win-" + backend + "-x64.zip";
            string zip = Path.Combine(Root, archive);
            Fetch("https://github.com/ggml-org/llama.cpp/releases/download/" + Build + "/" + archive, zip,
                backend == "cpu" ? "00c6c040dd4937e81dd1a0c9960a2e7c26d6b72eb80c0c69d4c42e1f679c21fc" : "846bee5b71f06f9b371939bba1d1abcda13944891eb5d7abe24ca66ba386514e", 0, cancel);
            Directory.CreateDirectory(Path.GetDirectoryName(server));
            using (var z = ZipFile.OpenRead(zip))
            {
                foreach (var e in z.Entries.Where(e => e.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                    e.ExtractToFile(Path.Combine(Path.GetDirectoryName(server), e.Name), true);
                z.Entries.Single(e => e.Name == "llama-server.exe").ExtractToFile(server, true);
            }
        }
        string prefix = "https://huggingface.co/" + item.repo + "/resolve/" + item.revision + "/";
        Fetch(prefix + item.name + ".gguf", Weight(item.sha), item.sha, item.bytes, cancel);
        Fetch(prefix + item.vision, Weight(item.visionSha), item.visionSha, item.visionBytes, cancel);
        cancel.ThrowIfCancellationRequested();
        File.WriteAllText(Path.Combine(Root, item.sha + ".backend"), backend);
    }

    internal static Process Launch(AiChoice item, out string url, out string key)
    {
        if (!item.Valid) throw new InvalidDataException();
        bool gpu = File.ReadAllText(Path.Combine(Root, item.sha + ".backend")) == "vulkan";
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        url = "http://127.0.0.1:" + port + "/v1"; key = Guid.NewGuid().ToString("N");
        var psi = new ProcessStartInfo(Engine(gpu ? "vulkan" : "cpu")) {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Root,
            Arguments = "--host 127.0.0.1 --port " + port + " --no-webui --alias cat --api-key " + key +
                " -c 8192 -np 1 -t " + Math.Min(6, Math.Max(1, Environment.ProcessorCount / 2)) + (gpu ? "" : " -ngl 0") +
                " --jinja --chat-template-kwargs \"{\\\"enable_thinking\\\":false}\" -m \"" + Weight(item.sha) + "\" --mmproj \"" + Weight(item.visionSha) + "\""
        };
        return Process.Start(psi);
    }
}
