using System.Text.RegularExpressions;

namespace AgentDock.Core;

/// <summary>
/// Desktop's gateway mode drops model ids that do not look like Claude (F5).
/// Keep the rule here so the editor can reject a custom alias before Desktop silently hides it.
/// </summary>
public static partial class ModelAliases
{
    public const string OneMillionSuffix = "[1m]";

    public static string DefaultAlias(Tier tier) => tier switch
    {
        Tier.Haiku => "claude-haiku-5-5",
        Tier.Sonnet => "claude-sonnet-5-5",
        _ => "claude-opus-5-5",
    };

    private static readonly string[] RequiredFragments = ["claude", "opus", "sonnet", "haiku", "fable"];

    // Fragments observed in Desktop 6.28899 that make the id disappear from the picker (F5).
    private static readonly string[] ForbiddenFragments =
        ["glm", "kimi", "qwen", "deepseek", "gpt", "minimax", "gemini", "llama", "mistral", "grok", "doubao", "ernie", "moonshot", "baichuan", "hunyuan", "openai"];

    [GeneratedRegex("^[a-z0-9][a-z0-9.\\-_]{2,80}$")]
    private static partial Regex Shape();

    /// <summary>Returns null when the alias is acceptable, otherwise a reason.</summary>
    public static string? Validate(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias)) return "별칭이 비어 있습니다.";
        var a = alias.Trim();
        if (!Shape().IsMatch(a)) return "소문자, 숫자, '-', '.', '_'만 쓸 수 있습니다.";
        if (!RequiredFragments.Any(a.Contains)) return "claude/opus/sonnet/haiku/fable 중 하나를 포함해야 Desktop 목록에 보입니다.";
        var bad = ForbiddenFragments.FirstOrDefault(f => a.Contains(f, StringComparison.Ordinal));
        if (bad is not null) return $"'{bad}' 조각이 들어간 이름은 Desktop이 목록에서 지웁니다.";
        return null;
    }

    /// <summary>Custom models have no tier keyword to lean on, so their id always starts with this.</summary>
    public const string CustomPrefix = "claude-";

    /// <summary><see cref="Validate"/> plus the custom-model rule: the id must start with "claude-" and name something after it.</summary>
    public static string? ValidateCustom(string alias)
    {
        var a = alias?.Trim() ?? "";
        if (!a.StartsWith(CustomPrefix, StringComparison.Ordinal) || a.Length == CustomPrefix.Length)
            return $"사용자 정의 모델 ID는 '{CustomPrefix}'로 시작하고 그 뒤에 이름이 있어야 합니다.";
        return Validate(a);
    }

    public static string StripOneMillion(string model) =>
        model.EndsWith(OneMillionSuffix, StringComparison.OrdinalIgnoreCase) ? model[..^OneMillionSuffix.Length] : model;
}
