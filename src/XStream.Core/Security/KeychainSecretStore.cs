using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace XStream.Core.Security;

/// <summary>
/// The macOS login Keychain, through Security.framework (SecItem*): each secret is a generic password with the service
/// "Vexel sign-ins" (see <see cref="SecretStore.Create"/>) and the key as its account.
/// <para>
/// The Keychain lets the app that saved an item read it without asking, and "the app" is its code signature: release
/// builds are signed with Vexel's own certificate (scripts/publish-macos.sh), so each update can read what the last one
/// saved. Vexel never shows the Keychain's password prompt: an item it may not read silently (saved by a build with
/// another signature, such as one run from source) counts as missing. macOS won't let it replace or delete such an
/// item either, so saving throws and <see cref="LayeredSecretStore"/> keeps that secret in the private file instead.
/// </para>
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class KeychainSecretStore : ISecretStore
{
    public KeychainSecretStore(string service)
    {
        Service = service;
        NoPrompts();
    }

    public string Service { get; }
    public string Name => "macOS Keychain";

    private const int Ok = 0, NotFound = -25300, Duplicate = -25299, InteractionNotAllowed = -25308, AuthFailed = -25293, InvalidOwnerEdit = -25244;

    /// <summary>Keychain errors that mean "you may not use this item without asking".</summary>
    private static bool NotAllowed(int status) => status is InteractionNotAllowed or AuthFailed;

    private static bool _noPrompts;
    /// <summary>Turns the Keychain's prompts off for this process: a call that would ask fails instead.</summary>
    private static void NoPrompts()
    {
        if (_noPrompts) return;
        _noPrompts = true;
        try { SecKeychainSetUserInteractionAllowed(false); } catch (Exception) { /* the query flag below still applies */ }
    }

    public string? Get(string key)
    {
        using var q = Query(key, (Cf.ReturnData, Cf.True), (Cf.MatchLimit, Cf.MatchLimitOne));
        int status = SecItemCopyMatching(q.Handle, out var data);
        if (status == NotFound) return null;
        if (NotAllowed(status))
        {
            Console.Error.WriteLine($"Secrets: the Keychain item for {key} was saved by another build of Vexel; sign in again to replace it");
            return null;
        }
        Check(status, "read");
        try
        {
            int len = (int)CFDataGetLength(data);
            var bytes = new byte[len];
            Marshal.Copy(CFDataGetBytePtr(data), bytes, 0, len);
            return Encoding.UTF8.GetString(bytes);
        }
        finally { CFRelease(data); }
    }

    public void Set(string key, string value)
    {
        using var bytes = Cf.Data(Encoding.UTF8.GetBytes(value));
        using var q = Query(key);
        using var change = Cf.Dictionary((Cf.ValueData, bytes.Handle));
        int status = SecItemUpdate(q.Handle, change.Handle);
        if (NotAllowed(status) || status == InvalidOwnerEdit)
            throw new IOException("Keychain save failed: an item saved by another build of Vexel is in the way");
        if (status == NotFound)
        {
            using var label = Cf.String($"{Service}: {key}");
            using var add = Query(key, (Cf.Label, label.Handle), (Cf.ValueData, bytes.Handle));
            status = SecItemAdd(add.Handle, IntPtr.Zero);
            if (status == Duplicate) throw new IOException("Keychain save failed: an item saved by another build of Vexel is in the way");
        }
        Check(status, "save");
        // macOS accepts an update to another build's item but still won't let us read it back: make sure we can.
        if (Get(key) != value) throw new IOException("Keychain save failed: an item saved by another build of Vexel is in the way");
    }

    public void Delete(string key)
    {
        using var q = Query(key);
        int status = SecItemDelete(q.Handle);
        if (status == NotFound || NotAllowed(status) || status == InvalidOwnerEdit) return; // another build's item: macOS keeps it
        Check(status, "delete");
    }

    private CfRef Query(string key, params (IntPtr Key, IntPtr Value)[] more)
    {
        using var svc = Cf.String(Service);
        using var acct = Cf.String(key);
        return Cf.Dictionary([(Cf.Class, Cf.GenericPassword), (Cf.AttrService, svc.Handle), (Cf.AttrAccount, acct.Handle),
            (Cf.UseAuthenticationUI, Cf.UseAuthenticationUIFail), .. more]);
    }

    private static void Check(int status, string what)
    {
        if (status != Ok) throw new IOException($"Keychain {what} failed (OSStatus {status})");
    }

    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [DllImport(Security)] private static extern int SecItemAdd(IntPtr attributes, IntPtr result);
    [DllImport(Security)] private static extern int SecItemCopyMatching(IntPtr query, out IntPtr result);
    [DllImport(Security)] private static extern int SecItemUpdate(IntPtr query, IntPtr attributesToUpdate);
    [DllImport(Security)] private static extern int SecItemDelete(IntPtr query);
    [DllImport(Security)] private static extern int SecKeychainSetUserInteractionAllowed(bool state); // deprecated, still honoured
    [DllImport(CoreFoundation)] private static extern IntPtr CFDataGetBytePtr(IntPtr data);
    [DllImport(CoreFoundation)] private static extern nint CFDataGetLength(IntPtr data);
    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr cf);

    /// <summary>A CoreFoundation object we made, released when disposed.</summary>
    private readonly struct CfRef(IntPtr handle) : IDisposable
    {
        public IntPtr Handle { get; } = handle;
        public void Dispose() { if (Handle != IntPtr.Zero) CFRelease(Handle); }
    }

    /// <summary>The few CoreFoundation pieces the queries need, and the Security constants (exported CFStringRefs).</summary>
    private static class Cf
    {
        [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithBytes(IntPtr alloc, byte[] bytes, nint length, uint encoding, bool external);
        [DllImport(CoreFoundation)] private static extern IntPtr CFDataCreate(IntPtr alloc, byte[] bytes, nint length);
        [DllImport(CoreFoundation)] private static extern IntPtr CFDictionaryCreate(IntPtr alloc, IntPtr[] keys, IntPtr[] values, nint count, IntPtr keyCallBacks, IntPtr valueCallBacks);

        private static readonly IntPtr SecLib = NativeLibrary.Load(Security), CfLib = NativeLibrary.Load(CoreFoundation);
        // A CFStringRef constant is a global variable holding the pointer; the callback structs are used by address.
        private static IntPtr Sym(IntPtr lib, string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(lib, name));

        public static readonly IntPtr Class = Sym(SecLib, "kSecClass"), GenericPassword = Sym(SecLib, "kSecClassGenericPassword"),
            AttrService = Sym(SecLib, "kSecAttrService"), AttrAccount = Sym(SecLib, "kSecAttrAccount"), Label = Sym(SecLib, "kSecAttrLabel"),
            ValueData = Sym(SecLib, "kSecValueData"), ReturnData = Sym(SecLib, "kSecReturnData"),
            MatchLimit = Sym(SecLib, "kSecMatchLimit"), MatchLimitOne = Sym(SecLib, "kSecMatchLimitOne"), True = Sym(CfLib, "kCFBooleanTrue"),
            UseAuthenticationUI = Sym(SecLib, "kSecUseAuthenticationUI"), UseAuthenticationUIFail = Sym(SecLib, "kSecUseAuthenticationUIFail");
        private static readonly IntPtr KeyCallBacks = NativeLibrary.GetExport(CfLib, "kCFTypeDictionaryKeyCallBacks"),
            ValueCallBacks = NativeLibrary.GetExport(CfLib, "kCFTypeDictionaryValueCallBacks");

        public static CfRef String(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            return new CfRef(CFStringCreateWithBytes(IntPtr.Zero, b, b.Length, 0x08000100 /* UTF-8 */, false));
        }

        public static CfRef Data(byte[] b) => new(CFDataCreate(IntPtr.Zero, b, b.Length));

        /// <summary>A dictionary; it retains its keys and values, so the caller's refs can go as usual.</summary>
        public static CfRef Dictionary(params (IntPtr Key, IntPtr Value)[] pairs) =>
            new(CFDictionaryCreate(IntPtr.Zero, pairs.Select(p => p.Key).ToArray(), pairs.Select(p => p.Value).ToArray(), pairs.Length, KeyCallBacks, ValueCallBacks));
    }
}
