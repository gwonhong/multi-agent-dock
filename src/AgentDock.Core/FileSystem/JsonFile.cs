using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDock.Core.FileSystem;

public static class JsonFile
{
    public static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonDocumentOptions ReadOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <summary>Reads a JSON object; missing, empty or non-object files yield null.</summary>
    public static JsonObject? ReadObject(string path)
    {
        if (!File.Exists(path)) return null;
        var text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text)) return null;
        return JsonNode.Parse(text, documentOptions: ReadOptions) as JsonObject;
    }

    public static JsonObject ReadObjectOrEmpty(string path)
    {
        try { return ReadObject(path) ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    /// <summary>Write via temp file + rename (same pattern Claude Code uses), retried briefly on sharing violations.</summary>
    public static void WriteAtomic(string path, JsonNode node) => WriteTextAtomic(path, ToText(node) + "\n");

    /// <summary>Indented JSON via Utf8JsonWriter (no serializer metadata needed, so it also works trimmed).</summary>
    public static string ToText(JsonNode node)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            node.WriteTo(w);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static void WriteTextAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = $"{path}.agentdock-{Environment.ProcessId}.tmp";
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 8)
            {
                Thread.Sleep(50 * (attempt + 1));
            }
            catch (UnauthorizedAccessException) when (attempt < 8)
            {
                Thread.Sleep(50 * (attempt + 1));
            }
            finally
            {
                if (File.Exists(tmp)) try { File.Delete(tmp); } catch { /* ignore */ }
            }
        }
    }
}
