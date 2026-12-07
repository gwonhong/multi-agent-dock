using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AgentDock.Core;
using AgentDock.Gateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

namespace AgentDock.Tests;

/// <summary>An Anthropic-compatible fake upstream that records what it received.</summary>
public sealed class MockUpstream : IAsyncDisposable
{
    public WebApplication App { get; }
    public JsonObject? LastBody { get; private set; }
    public IHeaderDictionary? LastHeaders { get; private set; }
    public string? LastPath { get; private set; }
    public bool CountTokensSupported { get; set; } = true;
    public int Requests;

    public MockUpstream()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseTestServer();
        App = b.Build();
        App.MapPost("/api/anthropic/v1/messages", async (HttpContext ctx) =>
        {
            await Capture(ctx);
            var model = LastBody!["model"]!.GetValue<string>();
            if (LastBody["stream"]?.GetValue<bool>() == true)
            {
                ctx.Response.ContentType = "text/event-stream";
                ctx.Response.Headers["request-id"] = "req_up_1";
                var sb = new StringBuilder();
                sb.Append("event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"m1\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"" + model + "\",\"content\":[],\"usage\":{\"input_tokens\":11,\"output_tokens\":1}}}\n\n");
                sb.Append("event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n");
                sb.Append("event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"hi from " + model + "\"}}\n\n");
                sb.Append("event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n");
                sb.Append("event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":7}}\n\n");
                sb.Append("event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
                await ctx.Response.WriteAsync(sb.ToString());
                return;
            }
            if (model == "boom")
            {
                ctx.Response.StatusCode = 429;
                await ctx.Response.WriteAsJsonAsync(new { type = "error", error = new { type = "rate_limit_error", message = "slow down" } });
                return;
            }
            await ctx.Response.WriteAsJsonAsync(new
            {
                id = "m2", type = "message", role = "assistant", model,
                content = new[] { new { type = "text", text = "hi from " + model } },
                stop_reason = "end_turn", usage = new { input_tokens = 5, output_tokens = 3 },
            });
        });
        App.MapPost("/api/anthropic/v1/messages/count_tokens", async (HttpContext ctx) =>
        {
            await Capture(ctx);
            if (!CountTokensSupported) { ctx.Response.StatusCode = 404; return; }
            await ctx.Response.WriteAsJsonAsync(new { input_tokens = 42 });
        });
        App.StartAsync().GetAwaiter().GetResult();
    }

    private async Task Capture(HttpContext ctx)
    {
        Interlocked.Increment(ref Requests);
        LastPath = ctx.Request.Path + ctx.Request.QueryString;
        LastHeaders = ctx.Request.Headers;
        LastBody = (JsonObject)(await JsonNode.ParseAsync(ctx.Request.Body))!;
    }

    public HttpMessageHandler Handler => App.GetTestServer().CreateHandler();

    public async ValueTask DisposeAsync() => await App.DisposeAsync();
}

public sealed class GatewayTests : IAsyncLifetime
{
    private const string Token = "adk_test_token";
    private MockUpstream _up = null!;
    private WebApplication _gw = null!;
    private HttpClient _client = null!;
    private readonly RequestLog _log = new();
    private StaticConfigSource _config = null!;

    public static WorkspaceRoute Route(string id = "ws1", UpstreamProtocol protocol = UpstreamProtocol.Anthropic, string? apiKey = "sk-up-secret", bool sonnet1M = true)
    {
        var m = Workspace.DefaultMappings();
        m.First(x => x.Tier == Tier.Haiku).UpstreamModel = "glm-4.5-air";
        m.First(x => x.Tier == Tier.Sonnet).UpstreamModel = "glm-4.6";
        m.First(x => x.Tier == Tier.Sonnet).Supports1M = sonnet1M;
        m.First(x => x.Tier == Tier.Opus).UpstreamModel = ""; // empty → Sonnet slot
        m.Add(new Mapping { Tier = null, Alias = "claude-k2", UpstreamModel = "kimi-k2" });
        var p = new Provider { Name = "mock", BaseUrl = "http://upstream/api/anthropic/", AuthScheme = AuthScheme.XApiKey, ApiKey = apiKey, Protocol = protocol };
        p.ExtraHeaders["X-Extra"] = "yes";
        return new WorkspaceRoute(id, Token, m, p);
    }

    public async Task InitializeAsync()
    {
        _up = new MockUpstream();
        _config = new StaticConfigSource(Route());
        _gw = GatewayServer.Build(new GatewayOptions
        {
            Config = _config,
            Log = _log,
            UpstreamHandler = _up.Handler,
            UseTestServer = true,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await _gw.StartAsync();
        _client = _gw.GetTestClient();
        _client.BaseAddress = new Uri("http://127.0.0.1/");
    }

    public async Task DisposeAsync()
    {
        await _gw.DisposeAsync();
        await _up.DisposeAsync();
    }

    private HttpRequestMessage Post(string path, object body, string? token = Token, string? beta = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        if (token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("anthropic-version", "2023-06-01");
        if (beta is not null) req.Headers.Add("anthropic-beta", beta);
        return req;
    }

    [Fact]
    public async Task Hello_needs_no_token_but_messages_do()
    {
        var hello = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/ws/ws1/api/hello"));
        Assert.Equal(HttpStatusCode.OK, hello.StatusCode);

        var noAuth = await _client.SendAsync(Post("/ws/ws1/v1/messages", new { model = "claude-sonnet-5-5", max_tokens = 1, messages = Array.Empty<object>() }, token: null));
        Assert.Equal(HttpStatusCode.Unauthorized, noAuth.StatusCode);
        var wrong = await _client.SendAsync(Post("/ws/ws1/v1/messages", new { model = "claude-sonnet-5-5" }, token: "nope"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(0, _up.Requests);

        var unknown = await _client.GetAsync("/ws/nope/api/hello");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task X_api_key_is_accepted_as_workspace_token()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/ws/ws1/v1/models");
        req.Headers.Add("x-api-key", Token);
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Foreign_host_header_is_rejected()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "http://evil.example/ws/ws1/api/hello");
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Models_lists_aliases_with_labels()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/ws/ws1/v1/models");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var json = JsonNode.Parse(await (await _client.SendAsync(req)).Content.ReadAsStringAsync())!;
        var ids = json["data"]!.AsArray().Select(d => d!["id"]!.GetValue<string>()).ToList();
        Assert.Equal(["claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5", "claude-k2"], ids);
        Assert.Equal("Opus → glm-4.6", json["data"]![0]!["display_name"]!.GetValue<string>());
        Assert.Equal("claude-k2 → kimi-k2", json["data"]![3]!["display_name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Custom_model_routes_to_its_upstream()
    {
        await _client.SendAsync(Post("/ws/ws1/v1/messages", new { model = "claude-k2", max_tokens = 1, messages = Array.Empty<object>() }));
        Assert.Equal("kimi-k2", _up.LastBody!["model"]!.GetValue<string>());
    }

    [Fact]
    public async Task Non_stream_message_is_mapped_and_model_restored()
    {
        var resp = await _client.SendAsync(Post("/ws/ws1/v1/messages?beta=true",
            new { model = "claude-sonnet-5-5[1m]", max_tokens = 16, messages = new[] { new { role = "user", content = "hi" } } },
            beta: "context-1m-2025-08-07,claude-code-20250219"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
        Assert.Equal("claude-sonnet-5-5[1m]", json["model"]!.GetValue<string>()); // client's alias back
        Assert.Equal("hi from glm-4.6", json["content"]![0]!["text"]!.GetValue<string>());

        // What the upstream saw: mapped model, provider key, no client token, 1M beta stripped, query kept.
        Assert.Equal("glm-4.6", _up.LastBody!["model"]!.GetValue<string>());
        Assert.Equal("/api/anthropic/v1/messages?beta=true", _up.LastPath);
        Assert.Equal("sk-up-secret", _up.LastHeaders!["x-api-key"].ToString());
        Assert.Equal("", _up.LastHeaders!.Authorization.ToString());
        Assert.Equal("claude-code-20250219", _up.LastHeaders!["anthropic-beta"].ToString());
        Assert.Equal("yes", _up.LastHeaders!["X-Extra"].ToString());

        var entry = _log.Recent(1)[0];
        Assert.Equal(("glm-4.6", "strip-1m", 200, 5, 3), (entry.Upstream, entry.Via, entry.Status, entry.InputTokens, entry.OutputTokens));
    }

    [Fact]
    public async Task Stream_message_rewrites_message_start_model()
    {
        var resp = await _client.SendAsync(Post("/ws/ws1/v1/messages", new { model = "claude-opus-5-5", max_tokens = 16, stream = true, messages = new[] { new { role = "user", content = "hi" } } }));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("text/event-stream", resp.Content.Headers.ContentType!.MediaType);
        Assert.Equal("req_up_1", resp.Headers.GetValues("request-id").Single());
        var text = await resp.Content.ReadAsStringAsync();
        Assert.Contains("\"model\":\"claude-opus-5-5\"", text);
        Assert.DoesNotContain("\"model\":\"glm-4.6\"", text);
        Assert.Contains("hi from glm-4.6", text); // opus slot empty → sonnet upstream
        Assert.Contains("event: message_stop", text);
        Assert.EndsWith("\n\n", text);
        var entry = _log.Recent(1)[0];
        Assert.Equal((11, 7, "glm-4.6"), (entry.InputTokens, entry.OutputTokens, entry.Upstream));
    }

    [Fact]
    public async Task Unknown_model_falls_back_to_sonnet_with_note()
    {
        var resp = await _client.SendAsync(Post("/ws/ws1/v1/messages", new { model = "glm-4.6", max_tokens = 1, messages = Array.Empty<object>() }));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("glm-4.6", _up.LastBody!["model"]!.GetValue<string>());
        Assert.Contains("Sonnet slot", _log.Recent(1)[0].Note);
    }

    [Fact]
    public async Task Tier_keyword_routes_haiku()
    {
        await _client.SendAsync(Post("/ws/ws1/v1/messages", new { model = "claude-3-5-haiku-20241022", max_tokens = 1, messages = Array.Empty<object>() }));
        Assert.Equal("glm-4.5-air", _up.LastBody!["model"]!.GetValue<string>());
    }

    [Fact]
    public async Task Unmapped_workspace_returns_400_without_calling_upstream()
    {
        var r = Route("empty");
        foreach (var m in r.Mappings) m.UpstreamModel = "";
        _config.Set(r);
        var resp = await _client.SendAsync(Post("/ws/empty/v1/messages", new { model = "claude-sonnet-5-5" }));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal(0, _up.Requests);
    }

    [Fact]
    public async Task Upstream_errors_pass_through()
    {
        var r = Route("err");
        r.Mappings.First(m => m.Tier == Tier.Sonnet).UpstreamModel = "boom";
        _config.Set(r);
        var resp = await _client.SendAsync(Post("/ws/err/v1/messages", new { model = "claude-sonnet-5-5" }));
        Assert.Equal((HttpStatusCode)429, resp.StatusCode);
        Assert.Contains("rate_limit_error", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Missing_key_and_unsupported_protocol_are_explained()
    {
        _config.Set(Route("nokey", apiKey: null));
        _config.Set(Route("chat", protocol: UpstreamProtocol.OpenAIChat));
        Assert.Equal((HttpStatusCode)503, (await _client.SendAsync(Post("/ws/nokey/v1/messages", new { model = "claude-sonnet-5-5" }))).StatusCode);
        Assert.Equal((HttpStatusCode)501, (await _client.SendAsync(Post("/ws/chat/v1/messages", new { model = "claude-sonnet-5-5" }))).StatusCode);
        Assert.Equal(0, _up.Requests);
    }

    [Fact]
    public async Task Count_tokens_forwards_or_estimates()
    {
        var body = new { model = "claude-haiku-5-5", messages = new[] { new { role = "user", content = new string('x', 400) } } };
        var json = JsonNode.Parse(await (await _client.SendAsync(Post("/ws/ws1/v1/messages/count_tokens", body))).Content.ReadAsStringAsync())!;
        Assert.Equal(42, json["input_tokens"]!.GetValue<int>());
        Assert.Equal("glm-4.5-air", _up.LastBody!["model"]!.GetValue<string>());

        _up.CountTokensSupported = false;
        json = JsonNode.Parse(await (await _client.SendAsync(Post("/ws/ws1/v1/messages/count_tokens", body))).Content.ReadAsStringAsync())!;
        Assert.True(json["input_tokens"]!.GetValue<int>() > 100);
        Assert.Equal("estimated", _log.Recent(1)[0].Note);
    }

    [Theory]
    [InlineData("https://x/api/anthropic", "/v1/messages", "https://x/api/anthropic/v1/messages")]
    [InlineData("https://x/api/anthropic/", "/v1/messages", "https://x/api/anthropic/v1/messages")]
    [InlineData("https://x/v1", "/v1/messages", "https://x/v1/messages")]
    public void Upstream_url_join(string b, string p, string expected) => Assert.Equal(expected, GatewayHandler.UpstreamUrl(b, p, ""));

    [Fact]
    public void Beta_filter_drops_only_1m()
    {
        Assert.Null(GatewayHandler.FilterBetas("context-1m-2025-08-07"));
        Assert.Equal("a,b", GatewayHandler.FilterBetas("a, context-1m-2025-08-07 ,b"));
    }
}
