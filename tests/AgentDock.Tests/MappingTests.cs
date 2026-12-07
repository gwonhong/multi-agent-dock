using AgentDock.Core;

namespace AgentDock.Tests;

public class MappingTests
{
    private static List<Mapping> Map(string? haiku = "up-haiku", string? sonnet = "up-sonnet", string? opus = "up-opus")
    {
        var m = Workspace.DefaultMappings();
        m.First(x => x.Tier == Tier.Haiku).UpstreamModel = haiku ?? "";
        m.First(x => x.Tier == Tier.Sonnet).UpstreamModel = sonnet ?? "";
        m.First(x => x.Tier == Tier.Opus).UpstreamModel = opus ?? "";
        return m;
    }

    [Theory]
    [InlineData("claude-sonnet-5-5", "up-sonnet", "exact")]
    [InlineData("CLAUDE-OPUS-5-5", "up-opus", "exact")]
    [InlineData("claude-sonnet-5-5[1m]", "up-sonnet", "strip-1m")]
    [InlineData("claude-3-5-haiku-20241022", "up-haiku", "tier:haiku")]
    [InlineData("claude-opus-4-1", "up-opus", "tier:opus")]
    [InlineData("claude-fable-5-2", "up-opus", "tier:opus")]
    [InlineData("glm-4.6", "up-sonnet", "fallback:sonnet")]
    public void Resolution_order(string requested, string upstream, string via)
    {
        var r = ModelMapper.Resolve(Map(), requested);
        Assert.NotNull(r);
        Assert.Equal(upstream, r.Upstream);
        Assert.Equal(via, r.Via);
    }

    [Fact]
    public void Empty_slot_uses_sonnet()
    {
        var m = Map(haiku: null, opus: "");
        Assert.Equal("up-sonnet", ModelMapper.Resolve(m, "claude-haiku-5-5")!.Upstream);
        Assert.Equal("up-sonnet", ModelMapper.EffectiveUpstream(m, Tier.Opus));
        Assert.Equal("Haiku → up-sonnet", ModelMapper.Label(m, Tier.Haiku));
    }

    [Fact]
    public void No_upstream_at_all_is_unmapped()
    {
        Assert.Null(ModelMapper.Resolve(Map(null, null, null), "claude-sonnet-5-5"));
        Assert.Null(ModelMapper.Resolve(Map(), ""));
    }

    [Theory]
    [InlineData("claude-sonnet-5-5", true)]
    [InlineData("my-opus", true)]
    [InlineData("claude-glm-4-6", false)]
    [InlineData("kimi-k2", false)]
    [InlineData("Claude-Sonnet", false)]
    [InlineData("foo-bar", false)]
    public void Alias_validation(string alias, bool ok) => Assert.Equal(ok, ModelAliases.Validate(alias) is null);

    [Theory]
    [InlineData("claude-k2", true)]
    [InlineData("claude-my-opus", true)]
    [InlineData("claude-", false)]
    [InlineData("claude", false)]
    [InlineData("my-opus", false)]          // tier aliases may skip the prefix, custom models may not
    [InlineData("sonnet-claude-x", false)]
    [InlineData("claude-kimi-k2", false)]   // still Desktop's forbidden fragments
    [InlineData("Claude-K2", false)]
    public void Custom_alias_must_start_with_claude(string alias, bool ok) => Assert.Equal(ok, ModelAliases.ValidateCustom(alias) is null);

    [Fact]
    public void Custom_models_resolve_exactly_before_tier_keywords()
    {
        var m = Map();
        m.Add(new Mapping { Alias = "claude-k2", UpstreamModel = "kimi-k2", Supports1M = true });
        m.Add(new Mapping { Alias = "claude-big-opus", UpstreamModel = "big" });
        m.Add(new Mapping { Alias = "claude-empty", UpstreamModel = "" });

        Assert.Equal("kimi-k2", ModelMapper.Resolve(m, "claude-k2")!.Upstream);
        Assert.Equal("strip-1m", ModelMapper.Resolve(m, "claude-k2[1m]")!.Via);
        Assert.Equal("big", ModelMapper.Resolve(m, "claude-big-opus")!.Upstream);       // not the opus slot
        Assert.Equal("up-opus", ModelMapper.Resolve(m, "claude-opus-4-1")!.Upstream);
        Assert.Equal("up-sonnet", ModelMapper.Resolve(m, "claude-empty")!.Upstream);   // empty falls back like slots
        Assert.Equal("claude-k2 → kimi-k2", ModelMapper.Label(m, m[3]));
        Assert.Equal("Sonnet → up-sonnet", ModelMapper.Label(m, m[1]));
    }
}
