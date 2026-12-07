using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDock.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace AgentDock.Gateway;

/// <summary>
/// Per-request logic: host check, /api/hello, token auth, alias → upstream mapping, Anthropic passthrough
/// (JSON + SSE) with the response model rewritten back to the client's alias.
/// </summary>
public sealed class GatewayHandler
{
    private static readonly string[] AllowedHosts = ["127.0.0.1", "localhost", "::1", "[::1]"];

    // Request headers that are ours or hop-by-hop: never forwarded upstream.
    private static readonly HashSet<string> DroppedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "x-api-key", "host", "content-length", "content-type", "cookie", "connection", "accept-encoding",
        "transfer-encoding", "keep-alive", "proxy-authorization", "te", "upgrade", "anthropic-beta", "origin", "referer",
    };

    private static readonly HashSet<string> DroppedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "content-length", "content-encoding", "transfer-encoding", "connection", "keep-alive", "set-cookie",
        "strict-transport-security", "alt-svc", "server", "date",
    };

    private readonly IGatewayConfigSource _config;
    private readonly RequestLog _log;
    private readonly HttpClient _http;

    public GatewayHandler(IGatewayConfigSource config, RequestLog log, HttpClient http)
    {
        _config = config;
        _log = log;
        _http = http;
    }

    public async Task HandleAsync(HttpContext ctx, string wsId, string sub)
    {
        var host = ctx.Request.Host.Host;
        if (!AllowedHosts.Contains(host, StringComparer.OrdinalIgnoreCase))
        {
            await Error(ctx, 403, "permission_error", "host not allowed");
            return;
        }

        var route = _config.Get(wsId);
        if (route is null)
        {
            await Error(ctx, 404, "not_found_error", $"unknown workspace {wsId}");
            return;
        }

        var method = ctx.Request.Method;
        sub = sub.TrimEnd('/');
        if (sub.Length == 0) sub = "/";

        // R2: Desktop probes <base>/api/hello without credentials during conversations.
        if (sub == "/api/hello" && (HttpMethods.IsHead(method) || HttpMethods.IsGet(method)))
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            if (HttpMethods.IsGet(method)) await ctx.Response.WriteAsync("""{"message":"hello"}""");
            return;
        }

        if (!TokenMatches(ctx.Request, route.Token))
        {
            await Error(ctx, 401, "authentication_error", "invalid workspace token");
            return;
        }

        if (HttpMethods.IsGet(method) && sub == "/v1/models")
        {
            await ListModels(ctx, route);
            return;
        }
        if (HttpMethods.IsGet(method) && sub.StartsWith("/v1/models/", StringComparison.Ordinal))
        {
            await GetModel(ctx, route, Uri.UnescapeDataString(sub["/v1/models/".Length..]));
            return;
        }
        if (HttpMethods.IsPost(method) && sub == "/v1/messages")
        {
            await Messages(ctx, route);
            return;
        }
        if (HttpMethods.IsPost(method) && sub == "/v1/messages/count_tokens")
        {
            await CountTokens(ctx, route);
            return;
        }
        await Error(ctx, 404, "not_found_error", $"unhandled {method} {sub}");
    }

    // ---------- auth ----------

    internal static string? PresentedToken(HttpRequest r)
    {
        var auth = r.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return auth[7..].Trim();
        var key = r.Headers["x-api-key"].ToString();
        return string.IsNullOrEmpty(key) ? null : key.Trim();
    }

    private static bool TokenMatches(HttpRequest r, string expected)
    {
        var presented = PresentedToken(r);
        if (presented is null || expected.Length == 0) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(expected));
    }

    // ---------- models ----------

    private static JsonObject ModelObject(WorkspaceRoute route, Mapping m) => new()
    {
        ["type"] = "model",
        ["id"] = m.Alias,
        ["display_name"] = ModelMapper.Label(route.Mappings, m),
        ["created_at"] = "2026-01-01T00:00:00Z",
    };

    private static Task ListModels(HttpContext ctx, WorkspaceRoute route)
    {
        var data = new JsonArray();
        foreach (var m in route.Mappings.Where(m => !m.IsCustom).OrderByDescending(m => m.Tier).Concat(route.Mappings.Where(m => m.IsCustom))) data.Add(ModelObject(route, m));
        var body = new JsonObject
        {
            ["data"] = data,
            ["has_more"] = false,
            ["first_id"] = data.FirstOrDefault()?["id"]?.DeepClone(),
            ["last_id"] = data.LastOrDefault()?["id"]?.DeepClone(),
        };
        return Json(ctx, 200, body);
    }

    private static Task GetModel(HttpContext ctx, WorkspaceRoute route, string id)
    {
        var m = route.Mappings.FirstOrDefault(x => string.Equals(x.Alias, ModelAliases.StripOneMillion(id), StringComparison.OrdinalIgnoreCase));
        return m is null ? Error(ctx, 404, "not_found_error", $"model {id}") : Json(ctx, 200, ModelObject(route, m));
    }

    // ---------- messages ----------

    private async Task Messages(HttpContext ctx, WorkspaceRoute route)
    {
        var sw = Stopwatch.StartNew();
        var body = await ReadJson(ctx);
        if (body is null)
        {
            await Error(ctx, 400, "invalid_request_error", "body must be a JSON object");
            return;
        }
        var clientModel = body["model"]?.GetValue<string>();
        var stream = body["stream"] is JsonValue sv && sv.TryGetValue<bool>(out var s) && s;
        var mapped = ModelMapper.Resolve(route.Mappings, clientModel);
        if (mapped is null)
        {
            Record(route, "messages", clientModel, null, null, 400, sw, stream, null, null, "no route");
            await Error(ctx, 400, "invalid_request_error", $"no upstream model is mapped for '{clientModel}'");
            return;
        }
        if (Unusable(route) is { } problem)
        {
            Record(route, "messages", clientModel, mapped.Upstream, mapped.Via, problem.Status, sw, stream, null, null, problem.Message);
            await Error(ctx, problem.Status, "api_error", problem.Message);
            return;
        }

        body["model"] = mapped.Upstream;
        using var req = BuildUpstreamRequest(ctx, route.Provider!, "/v1/messages", body);
        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ctx.RequestAborted.IsCancellationRequested)
        {
            Record(route, "messages", clientModel, mapped.Upstream, mapped.Via, 502, sw, stream, null, null, e.Message);
            await Error(ctx, 502, "api_error", "upstream unreachable: " + e.Message);
            return;
        }

        using (resp)
        {
            ctx.Response.StatusCode = (int)resp.StatusCode;
            CopyResponseHeaders(resp, ctx.Response);
            var isSse = resp.Content.Headers.ContentType?.MediaType?.Contains("event-stream", StringComparison.OrdinalIgnoreCase) == true;
            int? inTok = null, outTok = null;
            var note = mapped.Via == "fallback:sonnet" ? $"unknown model '{clientModel}' → Sonnet slot" : null;

            if (isSse && resp.IsSuccessStatusCode)
            {
                ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                (inTok, outTok) = await RelaySse(resp, ctx, clientModel!);
            }
            else
            {
                var text = await resp.Content.ReadAsStringAsync(ctx.RequestAborted);
                if (resp.IsSuccessStatusCode && TryRewriteJsonModel(text, clientModel!, out var rewritten, out inTok, out outTok)) text = rewritten;
                ctx.Response.ContentType = resp.Content.Headers.ContentType?.ToString() ?? "application/json";
                await ctx.Response.WriteAsync(text, ctx.RequestAborted);
            }
            Record(route, "messages", clientModel, mapped.Upstream, mapped.Via, (int)resp.StatusCode, sw, stream, inTok, outTok, note);
        }
    }

    private async Task CountTokens(HttpContext ctx, WorkspaceRoute route)
    {
        var sw = Stopwatch.StartNew();
        var body = await ReadJson(ctx);
        if (body is null)
        {
            await Error(ctx, 400, "invalid_request_error", "body must be a JSON object");
            return;
        }
        var clientModel = body["model"]?.GetValue<string>();
        var mapped = ModelMapper.Resolve(route.Mappings, clientModel);
        if (mapped is not null && Unusable(route) is null)
        {
            var upstreamBody = (JsonObject)body.DeepClone();
            upstreamBody["model"] = mapped.Upstream;
            using var req = BuildUpstreamRequest(ctx, route.Provider!, "/v1/messages/count_tokens", upstreamBody);
            try
            {
                using var resp = await _http.SendAsync(req, ctx.RequestAborted);
                var code = (int)resp.StatusCode;
                // "지원하면 전달, 아니면 추정": many Anthropic-compatible providers lack this endpoint.
                if (code is not (404 or 405 or 501))
                {
                    ctx.Response.StatusCode = code;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync(await resp.Content.ReadAsStringAsync(ctx.RequestAborted), ctx.RequestAborted);
                    Record(route, "count_tokens", clientModel, mapped.Upstream, mapped.Via, code, sw, false, null, null, null);
                    return;
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ctx.RequestAborted.IsCancellationRequested) { }
        }
        var estimate = EstimateTokens(body);
        Record(route, "count_tokens", clientModel, mapped?.Upstream, mapped?.Via, 200, sw, false, estimate, null, "estimated");
        await Json(ctx, 200, new JsonObject { ["input_tokens"] = estimate });
    }

    internal static int EstimateTokens(JsonObject body)
    {
        var chars = (body["messages"]?.ToJsonString().Length ?? 0) + (body["system"]?.ToJsonString().Length ?? 0) + (body["tools"]?.ToJsonString().Length ?? 0);
        return Math.Max(1, (int)Math.Ceiling(chars / 4.0));
    }

    private static (int Status, string Message)? Unusable(WorkspaceRoute route)
    {
        if (route.Provider is null) return (503, "이 워크스페이스에 프로바이더가 설정되지 않았습니다 (AgentDock에서 지정하세요).");
        if (route.Provider.ApiKeyUnreadable) return (503, "프로바이더 API 키를 이 PC에서 풀 수 없습니다. AgentDock에서 다시 입력하세요.");
        if (string.IsNullOrEmpty(route.Provider.ApiKey)) return (503, "프로바이더 API 키가 없습니다.");
        if (route.Provider.Protocol != UpstreamProtocol.Anthropic)
            return (501, $"{route.Provider.Protocol.ToDb()} 프로토콜 변환은 아직 지원하지 않습니다 (Phase 2). Anthropic Messages 프로바이더를 쓰세요.");
        return null;
    }

    // ---------- upstream plumbing ----------

    internal static string UpstreamUrl(string baseUrl, string path, string query)
    {
        var b = baseUrl.Trim().TrimEnd('/');
        if (b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) && path.StartsWith("/v1/", StringComparison.Ordinal)) path = path[3..];
        return b + path + query;
    }

    /// <summary>Drops 1M markers the upstream would not understand (3.2); everything else is passed through.</summary>
    internal static string? FilterBetas(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var kept = header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(b => !b.StartsWith("context-1m", StringComparison.OrdinalIgnoreCase))
            .ToList();
        return kept.Count == 0 ? null : string.Join(",", kept);
    }

    private static HttpRequestMessage BuildUpstreamRequest(HttpContext ctx, Provider p, string path, JsonObject body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, UpstreamUrl(p.BaseUrl, path, ctx.Request.QueryString.Value ?? ""));
        foreach (var (name, values) in ctx.Request.Headers)
        {
            if (DroppedRequestHeaders.Contains(name) || name.StartsWith(':')) continue;
            req.Headers.TryAddWithoutValidation(name, values.ToArray());
        }
        if (FilterBetas(ctx.Request.Headers["anthropic-beta"].ToString()) is { } betas) req.Headers.TryAddWithoutValidation("anthropic-beta", betas);
        if (!req.Headers.Contains("anthropic-version")) req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");

        if (p.AuthScheme == AuthScheme.Bearer) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", p.ApiKey);
        else req.Headers.TryAddWithoutValidation("x-api-key", p.ApiKey);
        foreach (var (k, v) in p.ExtraHeaders)
        {
            req.Headers.Remove(k);
            req.Headers.TryAddWithoutValidation(k, v);
        }
        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return req;
    }

    private static void CopyResponseHeaders(HttpResponseMessage from, HttpResponse to)
    {
        foreach (var (k, v) in from.Headers)
            if (!DroppedResponseHeaders.Contains(k)) to.Headers[k] = v.ToArray();
        foreach (var (k, v) in from.Content.Headers)
            if (!DroppedResponseHeaders.Contains(k)) to.Headers[k] = v.ToArray();
    }

    /// <summary>Streams SSE through line by line, rewriting message_start.message.model to the client alias.</summary>
    private static async Task<(int? In, int? Out)> RelaySse(HttpResponseMessage resp, HttpContext ctx, string clientModel)
    {
        int? inTok = null, outTok = null;
        await using var upstream = await resp.Content.ReadAsStreamAsync(ctx.RequestAborted);
        using var reader = new StreamReader(upstream, Encoding.UTF8);
        var output = ctx.Response.Body;
        var sb = new StringBuilder();
        while (await reader.ReadLineAsync(ctx.RequestAborted) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var (rewritten, i, o) = RewriteSseData(line, clientModel);
                line = rewritten;
                inTok ??= i;
                if (o is not null) outTok = o;
            }
            sb.Append(line).Append('\n');
            if (line.Length == 0)
            {
                await output.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), ctx.RequestAborted);
                await output.FlushAsync(ctx.RequestAborted);
                sb.Clear();
            }
        }
        if (sb.Length > 0)
        {
            await output.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), ctx.RequestAborted);
            await output.FlushAsync(ctx.RequestAborted);
        }
        return (inTok, outTok);
    }

    internal static (string Line, int? InputTokens, int? OutputTokens) RewriteSseData(string line, string clientModel)
    {
        var isStart = line.Contains("\"message_start\"", StringComparison.Ordinal);
        var isDelta = line.Contains("\"message_delta\"", StringComparison.Ordinal);
        if (!isStart && !isDelta) return (line, null, null);
        try
        {
            var payload = line[5..].TrimStart();
            if (JsonNode.Parse(payload) is not JsonObject o) return (line, null, null);
            var type = o["type"]?.GetValue<string>();
            if (type == "message_start" && o["message"] is JsonObject msg)
            {
                msg["model"] = clientModel;
                return ("data: " + o.ToJsonString(), TryInt(msg["usage"]?["input_tokens"]), null);
            }
            if (type == "message_delta") return (line, null, TryInt(o["usage"]?["output_tokens"]));
        }
        catch (JsonException) { }
        return (line, null, null);
    }

    internal static bool TryRewriteJsonModel(string text, string clientModel, out string rewritten, out int? inTok, out int? outTok)
    {
        rewritten = text;
        inTok = outTok = null;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject o || !o.ContainsKey("model")) return false;
            o["model"] = clientModel;
            inTok = TryInt(o["usage"]?["input_tokens"]);
            outTok = TryInt(o["usage"]?["output_tokens"]);
            rewritten = o.ToJsonString();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static int? TryInt(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    // ---------- helpers ----------

    private static async Task<JsonObject?> ReadJson(HttpContext ctx)
    {
        try
        {
            return await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Record(WorkspaceRoute route, string kind, string? clientModel, string? upstream, string? via, int status, Stopwatch sw, bool stream, int? inTok, int? outTok, string? note) =>
        _log.Add(new RequestEntry(DateTimeOffset.Now, route.WorkspaceId, kind, clientModel, upstream, via, status, sw.ElapsedMilliseconds, stream, inTok, outTok, note));

    private static Task Json(HttpContext ctx, int status, JsonNode body)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        return ctx.Response.WriteAsync(body.ToJsonString());
    }

    public static Task Error(HttpContext ctx, int status, string type, string message) =>
        Json(ctx, status, new JsonObject { ["type"] = "error", ["error"] = new JsonObject { ["type"] = type, ["message"] = message } });
}
