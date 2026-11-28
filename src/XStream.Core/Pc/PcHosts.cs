using System.Text.Json;
using System.Text.Json.Serialization;
using XStream.Core.Config;

namespace XStream.Core.Pc;

/// <summary>A gaming PC this device knows: where it was last seen, and its pinned certificate once paired.</summary>
public sealed record PcHost
{
    /// <summary>The PC's own id from serverinfo (a GUID). Before the first answer: "ip:" plus the address.</summary>
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Address { get; init; } = "";
    public int HttpPort { get; init; } = GameStreamPorts.Http;
    public int HttpsPort { get; init; } = GameStreamPorts.Https;
    /// <summary>The PC's certificate (PEM) learnt while pairing: HTTPS only talks to a PC presenting exactly this one.</summary>
    public string? ServerCertPem { get; init; }
    public string Mac { get; init; } = "";
    [JsonIgnore] public bool Paired => !string.IsNullOrEmpty(ServerCertPem);
}

/// <summary>
/// The saved PCs (~/.xstream/pc/hosts.json). Small and rarely written: each change rewrites the file. A PC found
/// on the network and a PC added by address merge by id once it has answered.
/// </summary>
public sealed class PcHostStore(string? root = null)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();
    private string FilePath => Path.Combine(PcIdentity.Folder(root), "hosts.json");

    public List<PcHost> Load()
    {
        lock (_gate)
            try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<PcHost>>(File.ReadAllText(FilePath)) ?? [] : []; }
            catch (Exception ex) when (ex is JsonException or IOException) { return []; }
    }

    private void Save(List<PcHost> hosts)
    {
        lock (_gate)
        {
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(hosts, Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
    }

    /// <summary>Add or update a PC (matched by id, else by address). Fields left empty in <paramref name="h"/> keep their saved values.</summary>
    public PcHost Upsert(PcHost h)
    {
        lock (_gate)
        {
            var all = Load();
            int i = all.FindIndex(x => x.Id == h.Id);
            if (i < 0) i = all.FindIndex(x => x.Address == h.Address && (x.Id.StartsWith("ip:") || h.Id.StartsWith("ip:")));
            if (i >= 0)
            {
                var old = all[i];
                h = h with
                {
                    Id = h.Id.StartsWith("ip:") && !old.Id.StartsWith("ip:") ? old.Id : h.Id,
                    Name = h.Name.Length > 0 ? h.Name : old.Name,
                    ServerCertPem = h.ServerCertPem ?? old.ServerCertPem,
                    Mac = h.Mac.Length > 0 ? h.Mac : old.Mac,
                };
                all[i] = h;
            }
            else
            {
                // A different PC now answers at a saved PC's address (addresses get reused): it replaces the old one,
                // whose pairing can't apply to it.
                if (!h.Id.StartsWith("ip:")) all.RemoveAll(x => x.Address == h.Address && x.HttpPort == h.HttpPort);
                all.Add(h);
            }
            Save(all);
            return h;
        }
    }

    /// <summary>Forget a PC's certificate (it was unpaired on the PC); null if it isn't saved.</summary>
    public PcHost? Unpin(string id)
    {
        lock (_gate)
        {
            var all = Load();
            int i = all.FindIndex(x => x.Id == id);
            if (i < 0) return null;
            all[i] = all[i] with { ServerCertPem = null };
            Save(all);
            return all[i];
        }
    }

    public void Remove(string id)
    {
        lock (_gate)
        {
            var all = Load();
            all.RemoveAll(x => x.Id == id);
            Save(all);
        }
    }

    public PcHost? Find(string idOrAddress)
    {
        var all = Load();
        // By address or name, the most recently added wins (two saved PCs can share an address on different ports).
        return all.FirstOrDefault(x => x.Id == idOrAddress) ?? all.LastOrDefault(x => x.Address == idOrAddress)
            ?? all.LastOrDefault(x => x.Name.Equals(idOrAddress, StringComparison.OrdinalIgnoreCase));
    }
}
