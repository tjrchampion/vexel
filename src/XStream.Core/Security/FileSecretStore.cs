using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace XStream.Core.Security;

/// <summary>
/// Secrets as files in a private folder (~/.xstream/secrets): readable only by you on macOS and Linux (the folder is
/// 0700, each file 0600), and encrypted with DPAPI on Windows, so only your Windows account on this PC can read them.
/// The fallback when there's no system store, and what tests use. The folder never goes into a diagnostics export.
/// </summary>
public sealed class FileSecretStore(string folder) : ISecretStore
{
    public string Folder { get; } = folder;
    public string Name => OperatingSystem.IsWindows() ? "Windows (DPAPI)" : "a private file";

    public string? Get(string key)
    {
        var path = PathFor(key);
        try
        {
            if (!File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            if (OperatingSystem.IsWindows()) bytes = Dpapi.Unprotect(bytes);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicFailure) { return null; }
    }

    public void Set(string key, string value)
    {
        EnsureFolder();
        var path = PathFor(key);
        var bytes = Encoding.UTF8.GetBytes(value);
        if (OperatingSystem.IsWindows()) bytes = Dpapi.Protect(bytes);
        var tmp = path + ".tmp";
        if (OperatingSystem.IsWindows()) File.WriteAllBytes(tmp, bytes);
        else
        {
            // Created owner-only from the start, so it's never readable by others even for a moment.
            using var f = new FileStream(tmp, new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            f.Write(bytes);
        }
        File.Move(tmp, path, overwrite: true);
    }

    public void Delete(string key)
    {
        try { File.Delete(PathFor(key)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void EnsureFolder()
    {
        if (OperatingSystem.IsWindows()) { Directory.CreateDirectory(Folder); return; }
        Directory.CreateDirectory(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try { File.SetUnixFileMode(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
    }

    /// <summary>Keys are our own short names; anything else is replaced so a key can never point outside the folder.</summary>
    private string PathFor(string key) =>
        Path.Combine(Folder, string.Concat(key.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_')).TrimStart('.'));
}

/// <summary>A DPAPI call failed (the file came from another Windows account or PC).</summary>
internal sealed class CryptographicFailure(string message) : Exception(message);

/// <summary>Windows DPAPI (CryptProtectData), current-user scope: only this Windows account on this PC can unprotect.</summary>
internal static class Dpapi
{
    private static readonly byte[] Entropy = "Vexel secrets v1"u8.ToArray();

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public IntPtr Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref Blob input, string? description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    private const int UiForbidden = 0x1;

    [SupportedOSPlatform("windows")]
    public static byte[] Protect(byte[] data) => Run(data, protect: true);

    [SupportedOSPlatform("windows")]
    public static byte[] Unprotect(byte[] data) => Run(data, protect: false);

    private static byte[] Run(byte[] data, bool protect)
    {
        var inHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        var entHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Size = data.Length, Data = inHandle.AddrOfPinnedObject() };
            var entropy = new Blob { Size = Entropy.Length, Data = entHandle.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref input, "Vexel", ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out var output)
                : CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!ok) throw new CryptographicFailure($"DPAPI error {Marshal.GetLastWin32Error()}");
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally { inHandle.Free(); entHandle.Free(); }
    }
}
