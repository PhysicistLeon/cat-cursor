// Build-time step: turns cat.hlsl into the two shader blobs the app embeds, so the app never
// spends seconds compiling the pixel shader when it starts. Run by CatCursor.csproj on Windows.
using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

public class CompileCatShader : Task
{
    [Required] public string Source { get; set; }
    [Required] public string OutputFolder { get; set; }

    [DllImport("d3dcompiler_47.dll")]
    static extern int D3DCompile(byte[] src, IntPtr size, string name, IntPtr defines, IntPtr includes, string entry, string target, uint flags, uint effects, out IntPtr code, out IntPtr errors);

    // ID3DBlob: GetBufferPointer is vtable slot 3, GetBufferSize slot 4.
    delegate IntPtr GetBuffer(IntPtr self);
    delegate IntPtr GetSize(IntPtr self);
    static T Slot<T>(IntPtr blob, int index) where T : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(blob);
        return (T)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, index * IntPtr.Size), typeof(T));
    }
    static IntPtr Bytes(IntPtr blob) => Slot<GetBuffer>(blob, 3)(blob);
    static int Length(IntPtr blob) => (int)Slot<GetSize>(blob, 4)(blob);

    public override bool Execute()
    {
        byte[] source = File.ReadAllBytes(Source);
        Directory.CreateDirectory(OutputFolder);
        return One(source, "vs", "vs_4_0", Path.Combine(OutputFolder, "cat_vs.cso"))
            && One(source, "fs", "ps_4_0", Path.Combine(OutputFolder, "cat_ps.cso"));
    }

    bool One(byte[] source, string entry, string target, string path)
    {
        int hr = D3DCompile(source, (IntPtr)source.Length, Path.GetFileName(Source), IntPtr.Zero, IntPtr.Zero, entry, target, 1 << 15, 0, out IntPtr code, out IntPtr errors);
        if (hr < 0)
        {
            Log.LogError("cat.hlsl: " + entry + " did not compile" + (errors != IntPtr.Zero ? ": " + Marshal.PtrToStringAnsi(Bytes(errors)) : " (0x" + hr.ToString("X8") + ")"));
            return false;
        }
        var bytes = new byte[Length(code)];
        Marshal.Copy(Bytes(code), bytes, 0, bytes.Length);
        File.WriteAllBytes(path, bytes);
        Marshal.Release(code);
        return true;
    }
}
