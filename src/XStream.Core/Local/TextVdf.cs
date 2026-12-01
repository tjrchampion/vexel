using System.Text;

namespace XStream.Core.Local;

/// <summary>
/// One block of Steam's text KeyValues format (appmanifest_*.acf, libraryfolders.vdf, localconfig.vdf): keys are
/// matched without regard to case, as Steam does, and a key written twice keeps its last value.
/// </summary>
public sealed class VdfNode
{
    private readonly Dictionary<string, object> _items = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<KeyValuePair<string, object>> Items => _items;
    public IEnumerable<(string Key, VdfNode Node)> Children => _items.Where(p => p.Value is VdfNode).Select(p => (p.Key, (VdfNode)p.Value));

    public string? this[string key] => _items.TryGetValue(key, out var v) ? v as string : null;
    public VdfNode? Child(string key) => _items.TryGetValue(key, out var v) ? v as VdfNode : null;

    /// <summary>Follows a path of blocks ("UserLocalConfigStore", "Software", "Valve", "Steam", "apps").</summary>
    public VdfNode? Path(params string[] keys)
    {
        var n = this;
        foreach (var k in keys) if ((n = n?.Child(k)) is null) return null;
        return n;
    }

    public long? Long(string key) => long.TryParse(this[key], out var v) ? v : null;

    internal void Set(string key, object value) => _items[key] = value;
}

/// <summary>Reads Steam's text KeyValues format. Lenient: a broken or cut-off file gives what was read before the damage.</summary>
public static class TextVdf
{
    public static VdfNode? Load(string path)
    {
        try { return File.Exists(path) ? Parse(File.ReadAllText(path)) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static VdfNode Parse(string text)
    {
        var root = new VdfNode();
        var stack = new Stack<VdfNode>();
        stack.Push(root);
        int i = 0;
        string? pendingKey = null;
        while (true)
        {
            var tok = Next(text, ref i, out bool quoted);
            if (tok is null) break;
            if (!quoted && tok == "{")
            {
                var child = new VdfNode();
                stack.Peek().Set(pendingKey ?? "", child);
                stack.Push(child);
                pendingKey = null;
            }
            else if (!quoted && tok == "}")
            {
                if (stack.Count > 1) stack.Pop();
                pendingKey = null;
            }
            else if (pendingKey is null) pendingKey = tok;
            else
            {
                stack.Peek().Set(pendingKey, tok);
                pendingKey = null;
            }
        }
        return root;
    }

    private static string? Next(string s, ref int i, out bool quoted)
    {
        quoted = false;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/') { while (i < s.Length && s[i] != '\n') i++; continue; }
            if (c is '{' or '}') { i++; return c.ToString(); }
            if (c == '"')
            {
                quoted = true;
                var sb = new StringBuilder();
                i++;
                while (i < s.Length && s[i] != '"')
                {
                    if (s[i] == '\\' && i + 1 < s.Length)
                    {
                        char e = s[++i];
                        sb.Append(e switch { 'n' => '\n', 't' => '\t', _ => e });
                    }
                    else sb.Append(s[i]);
                    i++;
                }
                i++; // closing quote
                return sb.ToString();
            }
            // An unquoted token (old files): up to whitespace or a brace.
            int start = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] is not ('{' or '}' or '"')) i++;
            return s[start..i];
        }
        return null;
    }
}
