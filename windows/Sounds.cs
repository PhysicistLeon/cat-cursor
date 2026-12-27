using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

/// Short sounds for what the cat does. The files are made by promo/sound.py and live inside the .exe.
static class Sounds
{
    public static readonly Dictionary<string, string[]> Families = BuildFamilies();
    public static readonly string[] Names = Families.Values.SelectMany(x => x).ToArray();
    static Dictionary<string, string[]> BuildFamilies()
    {
        var f = new Dictionary<string, string[]>
        {
            { "tap", new[] { "tap", "tap-2", "tap-3" } },
            { "tap2", new[] { "tap2", "tap2-2", "tap2-3" } },
            { "roll", new[] { "roll-2", "roll-4", "roll-5" } },
            { "purr", new[] { "purr", "purr-3" } },
            { "fall", new[] { "fall", "fall-2", "fall-3" } },
        };
        foreach (string a in Enum.GetNames(typeof(Animal))) { string n = "voice-" + a; f[n] = a == "dog" ? new[] { n, n + "-3" } : new[] { n, n + "-2", n + "-3" }; }
        return f;
    }
    static readonly Dictionary<string, string> last = new Dictionary<string, string>();
    static readonly Random rnd = new Random();
    /// A different variant every time, never the same one twice in a row.
    public static string Pick(string family, IEnumerable<string> allowed = null)
    {
        var list = allowed != null ? allowed.ToArray() : (Families.TryGetValue(family, out var all) ? all : new[] { family });
        if (list.Length == 0) return null;
        if (list.Length == 1) return list[0];
        lock (last)
        {
            string choice = list[rnd.Next(list.Length)];
            if (last.TryGetValue(family, out var prev) && choice == prev)
            {
                var rest = list.Where(x => x != prev).ToArray();
                if (rest.Length > 0) choice = rest[rnd.Next(rest.Length)];
            }
            last[family] = choice; return choice;
        }
    }
    public static string Name(Act a, Animal n)
    {
        switch (a)
        {
            case Act.leftPaw: case Act.bothPaws: return "tap";
            case Act.rightPaw: return "tap2";
            case Act.roll: case Act.purr: case Act.fall: return a.ToString();
            case Act.meow: return "voice-" + n;
            default: return null;
        }
    }
    [StructLayout(LayoutKind.Sequential, Pack = 2)] struct Format { public ushort tag, channels; public uint rate, bytes; public ushort align, bits, extra; }
    [StructLayout(LayoutKind.Sequential)] struct Header { public IntPtr data; public uint length, recorded; public IntPtr user; public uint flags, loops; public IntPtr next, reserved; }
    [DllImport("winmm.dll")] static extern int waveOutOpen(out IntPtr h, int device, ref Format f, IntPtr cb, IntPtr inst, int flags);
    [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr h);
    [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr h);

    sealed class Wave { public Format f; public short[] samples; }
    static readonly Dictionary<string, Wave> cache = new Dictionary<string, Wave>();
    static readonly Dictionary<string, DateTime> began = new Dictionary<string, DateTime>();
    static int playing;

    static string Tag(BinaryReader r) => System.Text.Encoding.ASCII.GetString(r.ReadBytes(4));
    /// A user's WAV has to be one the player understands: 16-bit PCM, mono or stereo, 0.01–8 s.
    public static void ValidateWav(string path)
    {
        using (var r = new BinaryReader(File.OpenRead(path)))
        {
            if (r.BaseStream.Length < 44 || Tag(r) != "RIFF") throw new InvalidDataException("sound");
            r.ReadInt32(); if (Tag(r) != "WAVE") throw new InvalidDataException("sound");
            bool fmt = false, data = false; int tag = 0, channels = 0, bits = 0; long rate = 0, bytes = 0, dataLen = 0;
            while (r.BaseStream.Position + 8 <= r.BaseStream.Length)
            {
                string id = Tag(r); int size = r.ReadInt32();
                if (size < 0 || r.BaseStream.Position + size > r.BaseStream.Length) throw new InvalidDataException("sound");
                long next = r.BaseStream.Position + size + (size & 1);
                if (id == "fmt ")
                {
                    if (size < 16) throw new InvalidDataException("sound");
                    tag = r.ReadUInt16(); channels = r.ReadUInt16(); rate = r.ReadUInt32(); bytes = r.ReadUInt32(); r.ReadUInt16(); bits = r.ReadUInt16(); fmt = true;
                }
                else if (id == "data") { data = true; dataLen = size; }
                r.BaseStream.Seek(next, SeekOrigin.Begin);
                if (fmt && data) break;
            }
            if (!fmt || !data || tag != 1 || bits != 16 || (channels != 1 && channels != 2) || rate < 8000 || rate > 192000 || bytes != rate * channels * 2 || dataLen < 1) throw new InvalidDataException("sound");
            double secs = (double)dataLen / bytes;
            if (secs < 0.01 || secs > 8) throw new InvalidDataException("sound");
        }
    }
    public static bool ValidFile(string path) { try { var w = Load(path, true); return w.samples.Length > 0 && w.f.bits == 16; } catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException) { return false; } }
    static Wave Load(string n, bool file = false)
    {
        string key = (file ? "file:" : "res:") + n;
        lock (cache)
        {
            if (cache.TryGetValue(key, out var hit)) return hit;
            using (var input = file ? (Stream)File.OpenRead(n) : (Stream)Assembly.GetExecutingAssembly().GetManifestResourceStream(n + ".wav") ?? throw new FileNotFoundException(n))
            using (var r = new BinaryReader(input))
            {
                var w = new Wave(); r.ReadBytes(12);
                while (w.samples == null)
                {
                    if (input.Position + 8 > input.Length) throw new InvalidDataException("sound");
                    string id = Tag(r); int size = r.ReadInt32();
                    if (size < 0 || input.Position + size > input.Length) throw new InvalidDataException("sound");
                    if (id == "fmt ")
                    {
                        if (size < 16) throw new InvalidDataException("sound");
                        w.f = new Format { tag = r.ReadUInt16(), channels = r.ReadUInt16(), rate = r.ReadUInt32(), bytes = r.ReadUInt32(), align = r.ReadUInt16(), bits = r.ReadUInt16() }; r.ReadBytes(size - 16);
                    }
                    else if (id == "data") { var b = r.ReadBytes(size); w.samples = new short[b.Length / 2]; Buffer.BlockCopy(b, 0, w.samples, 0, w.samples.Length * 2); }
                    else r.ReadBytes(size);
                    if ((size & 1) != 0 && input.Position < input.Length) r.ReadBytes(1);
                }
                if (w.f.tag != 1 || w.f.bits != 16 || w.f.channels < 1 || w.f.channels > 2) throw new InvalidDataException("sound");
                return cache[key] = w;
            }
        }
    }
    public static void Play(string family, string variant, string custom, double volume)
    {
        if (string.IsNullOrEmpty(family) || (string.IsNullOrEmpty(variant) && string.IsNullOrEmpty(custom))) return;
        lock (began)    // holding a volume key must not stutter
        {
            if (!family.StartsWith("tap") && began.TryGetValue(family, out var t) && (DateTime.UtcNow - t).TotalSeconds < 0.45) return;
            if (playing >= 6) return;
            began[family] = DateTime.UtcNow; playing++;
        }
        Queue(variant, custom, volume, () => { lock (began) playing--; });
    }
    /// Audition one variant, bypassing the repeat cooldown.
    public static void Preview(string variant, string custom, double volume)
    {
        if (string.IsNullOrEmpty(variant) && string.IsNullOrEmpty(custom)) return;
        Queue(variant, custom, volume, null);
    }
    static void Queue(string variant, string custom, double volume, Action done)
    {
        bool isFile = !string.IsNullOrEmpty(custom); string file = isFile ? custom : variant;
        ThreadPool.QueueUserWorkItem(_ =>      // waking the speakers must never stall the cat
        {
            try
            {
                try { Out(file, isFile, volume); }
                catch (Exception e) when (isFile && (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException))
                { if (!string.IsNullOrEmpty(variant)) Out(variant, false, volume); }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException) { }
            finally { done?.Invoke(); }
        });
    }
    static bool Out(string n, bool file, double volume)
    {
        var w = Load(n, file); var f = w.f; var s = Array.ConvertAll(w.samples, x => (short)(x * volume));
        if (waveOutOpen(out var h, -1, ref f, IntPtr.Zero, IntPtr.Zero, 0) != 0) return false;      // no speakers
        var pin = GCHandle.Alloc(s, GCHandleType.Pinned); int size = Marshal.SizeOf(typeof(Header)); var hdr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(new Header { data = pin.AddrOfPinnedObject(), length = (uint)s.Length * 2 }, hdr, false);
            if (waveOutPrepareHeader(h, hdr, size) != 0 || waveOutWrite(h, hdr, size) != 0) return false;
            var end = DateTime.UtcNow.AddSeconds((double)s.Length / f.channels / f.rate + 2);
            while ((((Header)Marshal.PtrToStructure(hdr, typeof(Header))).flags & 1) == 0 && DateTime.UtcNow < end) Thread.Sleep(15);
            return true;
        }
        finally { waveOutReset(h); waveOutUnprepareHeader(h, hdr, size); waveOutClose(h); pin.Free(); Marshal.FreeHGlobal(hdr); }
    }
    /// For the tests: the sounds that are missing or empty.
    public static string[] Broken() => Names.Where(n => { try { var w = Load(n); return w.samples.Length < 1000 || w.f.bits != 16; } catch (IOException) { return true; } }).ToArray();
}
