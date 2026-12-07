using System.Security.Cryptography;

namespace AgentDock.Core;

public enum UpstreamProtocol { Anthropic, OpenAIChat, OpenAIResponses }

public enum AuthScheme { Bearer, XApiKey }

/// <summary>.claude mode (4.2). DB values: user / isolated / isolated-all.</summary>
public enum ClaudeMode { User, Isolated, IsolatedAll }

/// <summary>Initial settings.json for isolated modes: start empty or copy ~/.claude/settings.json once.</summary>
public enum SettingsSeed { Empty, Copy }

/// <summary>Initial CLAUDE.md for isolated modes.</summary>
public enum ClaudeMdMode { None, Copy, Reference }

public enum Tier { Haiku, Sonnet, Opus }

public static class EnumText
{
    public static string ToDb(this UpstreamProtocol p) => p switch
    {
        UpstreamProtocol.Anthropic => "anthropic",
        UpstreamProtocol.OpenAIChat => "openai-chat",
        UpstreamProtocol.OpenAIResponses => "openai-responses",
        _ => throw new ArgumentOutOfRangeException(nameof(p)),
    };

    public static UpstreamProtocol ParseProtocol(string s) => s switch
    {
        "anthropic" => UpstreamProtocol.Anthropic,
        "openai-chat" => UpstreamProtocol.OpenAIChat,
        "openai-responses" => UpstreamProtocol.OpenAIResponses,
        _ => throw new FormatException($"unknown protocol '{s}'"),
    };

    public static string ToDb(this AuthScheme a) => a == AuthScheme.Bearer ? "bearer" : "x-api-key";
    public static AuthScheme ParseAuth(string s) => s == "x-api-key" ? AuthScheme.XApiKey : AuthScheme.Bearer;

    public static string ToDb(this ClaudeMode m) => m switch
    {
        ClaudeMode.User => "user",
        ClaudeMode.Isolated => "isolated",
        ClaudeMode.IsolatedAll => "isolated-all",
        _ => throw new ArgumentOutOfRangeException(nameof(m)),
    };

    public static ClaudeMode ParseClaudeMode(string s) => s switch
    {
        "user" => ClaudeMode.User,
        "isolated" => ClaudeMode.Isolated,
        "isolated-all" => ClaudeMode.IsolatedAll,
        _ => throw new FormatException($"unknown claude_mode '{s}'"),
    };

    public static string ToDb(this SettingsSeed s) => s == SettingsSeed.Copy ? "copy" : "empty";
    public static SettingsSeed ParseSettingsSeed(string? s) => s == "empty" ? SettingsSeed.Empty : SettingsSeed.Copy;

    public static string ToDb(this ClaudeMdMode m) => m switch
    {
        ClaudeMdMode.None => "none",
        ClaudeMdMode.Copy => "copy",
        _ => "reference",
    };

    public static ClaudeMdMode ParseClaudeMdMode(string? s) => s switch
    {
        "none" => ClaudeMdMode.None,
        "copy" => ClaudeMdMode.Copy,
        _ => ClaudeMdMode.Reference,
    };

    public static string ToDb(this Tier t) => t switch
    {
        Tier.Haiku => "haiku",
        Tier.Sonnet => "sonnet",
        Tier.Opus => "opus",
        _ => throw new ArgumentOutOfRangeException(nameof(t)),
    };

    public static Tier ParseTier(string s) => s switch
    {
        "haiku" => Tier.Haiku,
        "sonnet" => Tier.Sonnet,
        "opus" => Tier.Opus,
        _ => throw new FormatException($"unknown tier '{s}'"),
    };

    public static string Display(this Tier t) => t switch
    {
        Tier.Haiku => "Haiku",
        Tier.Sonnet => "Sonnet",
        _ => "Opus",
    };
}

public sealed class Provider
{
    public string Id { get; set; } = Ids.New();
    public string Name { get; set; } = "";
    public string? PresetKey { get; set; }
    public UpstreamProtocol Protocol { get; set; } = UpstreamProtocol.Anthropic;
    public string BaseUrl { get; set; } = "";
    public AuthScheme AuthScheme { get; set; } = AuthScheme.XApiKey;
    public Dictionary<string, string> ExtraHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Decrypted key. Null when absent or when DPAPI could not unseal it (other PC/user) — see <see cref="ApiKeyUnreadable"/>.</summary>
    public string? ApiKey { get; set; }

    /// <summary>A key is stored but DPAPI failed to decrypt it: ask the user to enter it again (2.4).</summary>
    public bool ApiKeyUnreadable { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class Mapping
{
    /// <summary>Haiku/Sonnet/Opus slot, or null for a user-added custom model (alias starts with "claude-").</summary>
    public Tier? Tier { get; set; }

    public bool IsCustom => Tier is null;

    /// <summary>Client-facing Claude-safe model id, e.g. claude-sonnet-5-5.</summary>
    public string Alias { get; set; } = "";

    /// <summary>Upstream model. Empty = falls back to the Sonnet slot (CC Switch rule).</summary>
    public string UpstreamModel { get; set; } = "";

    public bool Supports1M { get; set; }

    public Mapping Clone() => new() { Tier = Tier, Alias = Alias, UpstreamModel = UpstreamModel, Supports1M = Supports1M };
}

/// <summary>Icon description stored in <c>workspaces.icon</c>; the rendered file is always icons\&lt;id&gt;.ico.</summary>
public sealed class IconSpec
{
    /// <summary>"badge" (color + text) or "image" (user-picked file).</summary>
    public string Kind { get; set; } = "badge";
    public string Color { get; set; } = "#D97757";
    public string Text { get; set; } = "";
    public string? Source { get; set; }
}

public sealed class Workspace
{
    public string Id { get; set; } = Ids.New();
    public string Name { get; set; } = "";
    public IconSpec Icon { get; set; } = new();
    public string? ProviderId { get; set; }
    public ClaudeMode ClaudeMode { get; set; } = ClaudeMode.Isolated;
    public SettingsSeed SettingsSeed { get; set; } = SettingsSeed.Copy;
    public ClaudeMdMode ClaudeMdMode { get; set; } = ClaudeMdMode.Reference;
    public string? GitIdentityJson { get; set; }
    public Dictionary<string, string> Env { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> EgressHosts { get; set; } = Prep.EgressHosts.Default;

    /// <summary>Per-workspace local token Desktop presents to the gateway (never the provider key — F7).</summary>
    public string GatewayToken { get; set; } = Ids.NewToken();

    public int SortOrder { get; set; }
    public bool Pinned { get; set; }

    /// <summary>A change that only takes effect after Desktop restarts (model labels, isolation) was saved while running.</summary>
    public bool RestartPending { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastLaunchedAt { get; set; }
    public List<Mapping> Mappings { get; set; } = DefaultMappings();

    public Mapping Slot(Tier tier) => Mappings.First(m => m.Tier == tier);

    /// <summary>User-added models, in display order (they follow the three tier slots).</summary>
    public IEnumerable<Mapping> CustomModels => Mappings.Where(m => m.IsCustom);

    public static List<Mapping> DefaultMappings() =>
    [
        new() { Tier = Tier.Haiku, Alias = ModelAliases.DefaultAlias(Tier.Haiku) },
        new() { Tier = Tier.Sonnet, Alias = ModelAliases.DefaultAlias(Tier.Sonnet) },
        new() { Tier = Tier.Opus, Alias = ModelAliases.DefaultAlias(Tier.Opus) },
    ];
}

public static class Ids
{
    private const string Alphabet = "abcdefghijkmnpqrstuvwxyz23456789";

    /// <summary>Short random id (keeps workspace paths short).</summary>
    public static string New(int length = 8)
    {
        Span<char> c = stackalloc char[length];
        for (var i = 0; i < length; i++) c[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(c);
    }

    public static string NewToken() => "adk_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
}
