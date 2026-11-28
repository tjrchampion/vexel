using System.Diagnostics;

namespace XStream.Core.Security;

/// <summary>
/// The Linux keyring (GNOME Keyring, KWallet) through libsecret's secret-tool: attributes service=Vexel and key=name.
/// The value goes through standard input, never the command line. Missing or failing (no keyring daemon, e.g. the
/// Steam Deck's Game Mode): <see cref="LayeredSecretStore"/> falls back to a private file.
/// </summary>
public sealed class SecretToolStore(string service) : ISecretStore
{
    private static readonly string? Tool = new[] { "/usr/bin/secret-tool", "/usr/local/bin/secret-tool", "/bin/secret-tool" }.FirstOrDefault(File.Exists);
    public static bool Available => Tool is not null;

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
