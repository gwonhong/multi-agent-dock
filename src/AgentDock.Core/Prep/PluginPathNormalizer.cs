using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentDock.Core.FileSystem;

namespace AgentDock.Core.Prep;

/// <summary>
/// Plugin metadata in the shared ~/.claude\plugins records absolute paths. When a workspace installs through its
/// junction, the workspace path (…\.agent-dock\workspaces\&lt;id&gt;\claude\plugins\…) leaks into the shared files and
/// Desktop then uses it verbatim (4.2). This rewrites such prefixes back to ~/.claude\plugins.
/// Also catches paths left by deleted workspaces (any id).
/// </summary>
public sealed class PluginPathNormalizer
{
    public static readonly string[] Files = ["installed_plugins.json", "known_marketplaces.json"];

    private readonly AgentDockPaths _paths;
    private readonly Regex _prefix;
    private readonly string _replacement;

    public PluginPathNormalizer(AgentDockPaths paths)
    {
        _paths = paths;
        var root = Regex.Escape(paths.WorkspacesDir.TrimEnd('\\')).Replace(@"\\", @"[\\/]");
        _prefix = new Regex($@"^{root}[\\/][^\\/]+[\\/]claude[\\/]plugins(?=[\\/]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        _replacement = paths.UserPluginsDir.TrimEnd('\\');
    }

    /// <summary>Normalizes both metadata files. Returns the number of string values rewritten.</summary>
    public int NormalizeAll()
    {
        var total = 0;
        foreach (var f in Files) total += NormalizeFile(Path.Combine(_paths.UserPluginsDir, f));
        return total;
    }

    public int NormalizeFile(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return 0;
                var text = File.ReadAllText(path);
                // Cheap pre-check so we never race Claude Code's own writes unless there is something to fix.
                if (text.IndexOf("workspaces", StringComparison.OrdinalIgnoreCase) < 0) return 0;
                var node = JsonNode.Parse(text);
                if (node is null) return 0;
                var changed = Rewrite(node);
                if (changed == 0) return 0;
                // Make sure the file did not change under us between read and write.
                if (File.ReadAllText(path) != text) throw new IOException("changed during normalization");
                JsonFile.WriteAtomic(path, node);
                return changed;
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException or JsonException) && attempt < 5)
            {
                Thread.Sleep(100 * (attempt + 1));
            }
        }
    }

    internal string? RewriteValue(string s)
    {
        var m = _prefix.Match(s);
        return m.Success ? _replacement + s[m.Length..] : null;
    }

    private int Rewrite(JsonNode node)
    {
        var count = 0;
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToList())
                {
                    var child = o[key];
                    if (child is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        if (RewriteValue(s) is { } r) { o[key] = r; count++; }
                    }
                    else if (child is not null) count += Rewrite(child);
                }
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                {
                    var child = a[i];
                    if (child is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        if (RewriteValue(s) is { } r) { a[i] = r; count++; }
                    }
                    else if (child is not null) count += Rewrite(child);
                }
                break;
        }
        return count;
    }
}
