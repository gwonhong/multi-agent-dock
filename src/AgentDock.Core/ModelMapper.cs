namespace AgentDock.Core;

public sealed record MappedModel(Mapping Slot, string Upstream, string Via);

/// <summary>
/// Client alias → upstream model (port of CC Switch <c>map_proxy_request_model</c>, 3.2):
/// exact alias (tier slots and custom models) → alias without [1m] → tier keyword (fable → opus) → Sonnet slot → none (400).
/// </summary>
public static class ModelMapper
{
    /// <summary>Upstream for a slot; empty slots use the Sonnet slot's model (CC Switch fallback).</summary>
    public static string? EffectiveUpstream(IReadOnlyList<Mapping> mappings, Tier tier)
    {
        var slot = mappings.FirstOrDefault(m => m.Tier == tier);
        return slot is null ? SonnetUpstream(mappings) : EffectiveUpstream(mappings, slot);
    }

    /// <summary>Upstream for any mapping (tier slot or custom model); empty falls back to the Sonnet slot.</summary>
    public static string? EffectiveUpstream(IReadOnlyList<Mapping> mappings, Mapping slot) =>
        string.IsNullOrWhiteSpace(slot.UpstreamModel) ? SonnetUpstream(mappings) : slot.UpstreamModel.Trim();

    private static string? SonnetUpstream(IReadOnlyList<Mapping> mappings)
    {
        var sonnet = mappings.FirstOrDefault(m => m.Tier == Tier.Sonnet);
        return string.IsNullOrWhiteSpace(sonnet?.UpstreamModel) ? null : sonnet.UpstreamModel.Trim();
    }

    public static MappedModel? Resolve(IReadOnlyList<Mapping> mappings, string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return null;
        var req = requested.Trim();

        var hit = mappings.FirstOrDefault(m => string.Equals(m.Alias, req, StringComparison.OrdinalIgnoreCase));
        if (hit is not null) return Make(mappings, hit, "exact");

        var stripped = ModelAliases.StripOneMillion(req);
        hit = mappings.FirstOrDefault(m => string.Equals(m.Alias, stripped, StringComparison.OrdinalIgnoreCase));
        if (hit is not null) return Make(mappings, hit, "strip-1m");

        var lower = stripped.ToLowerInvariant();
        foreach (var (keyword, tier) in new[] { ("opus", Tier.Opus), ("sonnet", Tier.Sonnet), ("haiku", Tier.Haiku), ("fable", Tier.Opus) })
        {
            if (!lower.Contains(keyword)) continue;
            hit = mappings.FirstOrDefault(m => m.Tier == tier);
            if (hit is not null) return Make(mappings, hit, "tier:" + tier.ToDb());
        }

        hit = mappings.FirstOrDefault(m => m.Tier == Tier.Sonnet);
        return hit is null ? null : Make(mappings, hit, "fallback:sonnet");
    }

    private static MappedModel? Make(IReadOnlyList<Mapping> mappings, Mapping slot, string via)
    {
        var upstream = EffectiveUpstream(mappings, slot);
        return upstream is null ? null : new MappedModel(slot, upstream, via);
    }

    public static string Label(IReadOnlyList<Mapping> mappings, Tier tier) =>
        $"{tier.Display()} → {EffectiveUpstream(mappings, tier) ?? "(미설정)"}";

    /// <summary>Picker label: "Sonnet → glm-4.6" for tier slots, "claude-x → kimi-k2" for custom models.</summary>
    public static string Label(IReadOnlyList<Mapping> mappings, Mapping slot) =>
        slot.Tier is { } t ? Label(mappings, t) : $"{slot.Alias} → {EffectiveUpstream(mappings, slot) ?? "(미설정)"}";
}
