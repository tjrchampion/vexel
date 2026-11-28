namespace XStream.Core.Security;

/// <summary>
/// Moves the secrets older versions kept as plain files into the secret store, once:
/// ~/.xstream/tokens.json (the Microsoft sign-in), live-key (the Go live key) and pc/client.key (this device's
/// GameStream key). For each file: a copy is made beside it (.bak), the text is saved to the store and read back,
/// and only when the store gives back exactly the same text are the file and its copy deleted. Anything that goes
/// wrong leaves the file (or, if the file itself went, its copy) where it was, and it's tried again next launch.
/// </summary>
public static class SecretMigration
{
    /// <summary>The old files (relative to the data folder) and where each goes.</summary>
    public static readonly IReadOnlyList<(string File, string Key)> Files =
    [
        ("tokens.json", SecretStore.XboxTokens),
        ("live-key", SecretStore.LiveKey),
        (Path.Combine("pc", "client.key"), SecretStore.PcClientKey),
    ];

    /// <summary>Moves what's there; returns the keys moved this time.</summary>
    public static IReadOnlyList<string> Run(ISecretStore store, string root, Action<string>? log = null)
    {
        log ??= m => Console.Error.WriteLine("Secrets: " + m);
        var moved = new List<string>();
        foreach (var (file, key) in Files)
        {
            string path = Path.Combine(root, file), backup = path + ".bak";
            // A move cut short after the file went: its copy is the one to use.
            string? source = File.Exists(path) ? path : File.Exists(backup) ? backup : null;
            if (source is null) continue;
            try
            {
                string text = File.ReadAllText(source);
                if (source == path) File.Copy(path, backup, overwrite: true);
                // A file still here although the store has one: an older Vexel wrote it since, so it's the newer one.
                store.Set(key, text);
                if (store.Get(key) != text) { log($"{file}: the store gave back something else; keeping the file"); continue; }
                File.Delete(path);
                File.Delete(backup);
                moved.Add(key);
                log($"moved {file} into {store.Name}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"{file}: couldn't move it ({ex.Message}); keeping the file");
            }
        }
        return moved;
    }
}
