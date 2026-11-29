using System.Diagnostics;

namespace XStream.Core.Security;

/// <summary>
/// The Linux keyring (GNOME Keyring, KWallet) through libsecret's secret-tool: attributes service=Vexel and key=name.
/// The value goes through standard input, never the command line. Missing or failing (no keyring daemon, e.g. the
/// Steam Deck's Game Mode): <see cref="LayeredSecretStore"/> falls back to a private file.
/// <para>
/// Like the Mac's Keychain store, it never causes a prompt: a locked keyring (or a KDE wallet nobody has set up)
/// makes secret-tool open an unlock or setup dialog and wait, unseen in Game Mode. So it's only used when the Secret
/// Service is already running and its default collection is unlocked, checked over D-Bus without starting anything
/// (<see cref="Usable"/>); otherwise Vexel keeps its secrets in the private file.
/// </para>
/// </summary>
public sealed class SecretToolStore(string service) : ISecretStore
{
    private static readonly string? Tool = new[] { "/usr/bin/secret-tool", "/usr/local/bin/secret-tool", "/bin/secret-tool" }.FirstOrDefault(File.Exists);
    public static bool Available => Tool is not null;

    private static bool? _usable;
    /// <summary>secret-tool is there and the keyring is running and unlocked, so using it won't prompt (checked once).</summary>
    public static bool Usable => _usable ??= Available && KeyringUnlocked();

    private static readonly string? Busctl = new[] { "/usr/bin/busctl", "/bin/busctl" }.FirstOrDefault(File.Exists);

    /// <summary>
    /// Asks the Secret Service whether its default collection is locked, with D-Bus auto-start off, so a keyring that
    /// isn't running stays that way (starting KWallet can open its setup wizard). False if it can't tell.
    /// </summary>
    private static bool KeyringUnlocked()
    {
        if (Busctl is null) return false;
        try
        {
            var psi = new ProcessStartInfo(Busctl) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "--user", "--auto-start=no", "get-property", "org.freedesktop.secrets",
                         "/org/freedesktop/secrets/aliases/default", "org.freedesktop.Secret.Collection", "Locked" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return false;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } return false; }
            return p.ExitCode == 0 && IsUnlocked(output.GetAwaiter().GetResult());
        }
        catch (Exception) { return false; }
    }

    /// <summary>busctl's answer for the Locked property: "b false" means unlocked. Public for tests.</summary>
    public static bool IsUnlocked(string busctlOutput) => busctlOutput.Trim() == "b false";

    public string Name => "the system keyring";

    public string? Get(string key)
    {
        var (code, output) = Run(null, "lookup", "service", service, "key", key);
        return code == 0 && output.Length > 0 ? output : null; // 1 with no output: not found
    }

    public void Set(string key, string value)
    {
        var (code, _) = Run(value, "store", "--label", $"{service}: {key}", "service", service, "key", key);
        if (code != 0) throw new IOException($"secret-tool store failed ({code})");
    }

    public void Delete(string key) => Run(null, "clear", "service", service, "key", key);

    private static (int Code, string Output) Run(string? input, params string[] args)
    {
        var psi = new ProcessStartInfo(Tool ?? throw new IOException("secret-tool isn't installed"))
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new IOException("secret-tool didn't start");
        if (input is not null) p.StandardInput.Write(input);
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(10_000)) { try { p.Kill(); } catch { } throw new IOException("secret-tool didn't answer"); }
        return (p.ExitCode, output.GetAwaiter().GetResult());
    }
}
