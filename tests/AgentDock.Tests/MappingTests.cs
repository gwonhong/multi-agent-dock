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
}
