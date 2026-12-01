// Mock mapping gateway for Phase 0 spikes.
// - Routes /ws/<wsId>/v1/... per workspace (one process, many workspaces)
// - Checks the per-workspace token (Authorization: Bearer or x-api-key)
// - Maps Claude-safe aliases -> "upstream" model names (no real upstream: replies are synthesized)
// - Speaks Anthropic Messages (JSON + SSE), /v1/models, /v1/messages/count_tokens
// - Logs every request (no secrets) to requests.jsonl for analysis
//
// Mock behaviour of /v1/messages:
//   * normal text  -> "[mock <ws> | <client model> -> <upstream>] ..." echo
//   * last user text contains MOCK_TOOL and a shell tool is offered -> one tool_use call (echo command),
//     then after the tool_result arrives -> text reply quoting the result
//
// Usage: node server.mjs <config.json>
import http from "node:http";
import fs from "node:fs";
import path from "node:path";
import crypto from "node:crypto";

const configPath = path.resolve(process.argv[2] ?? "config.json");
const logPath = path.join(path.dirname(configPath), "requests.jsonl");
let config = loadConfig();
fs.watchFile(configPath, { interval: 500 }, () => {
  try { config = loadConfig(); console.log("[mock] config reloaded"); } catch (e) { console.error("[mock] reload failed", e.message); }
});

function loadConfig() {
  return JSON.parse(fs.readFileSync(configPath, "utf8"));
}

const TIERS = ["opus", "sonnet", "haiku", "fable"];

// Resolution order (ported idea from CC Switch map_proxy_request_model):
// exact -> strip [1m] -> tier keyword (fable falls back to opus) -> sonnet slot -> null
function mapModel(ws, requested) {
  const routes = ws.routes ?? {};
  if (!requested) return null;
  if (routes[requested]) return { alias: requested, ...routes[requested] };
  const stripped = requested.replace(/\[1m\]$/i, "");
  if (routes[stripped]) return { alias: stripped, ...routes[stripped] };
  const lower = stripped.toLowerCase();
  for (const tier of TIERS) {
    if (!lower.includes(tier)) continue;
    const want = tier === "fable" ? ["fable", "opus"] : [tier];
    for (const t of want) {
      const hit = Object.entries(routes).find(([, r]) => r.tier === t);
      if (hit) return { alias: hit[0], ...hit[1], via: `tier:${t}` };
    }
  }
  const sonnet = Object.entries(routes).find(([, r]) => r.tier === "sonnet");
  return sonnet ? { alias: sonnet[0], ...sonnet[1], via: "fallback:sonnet" } : null;
}

function log(entry) {
  fs.appendFileSync(logPath, JSON.stringify({ ts: new Date().toISOString(), ...entry }) + "\n");
}

function send(res, status, obj, headers = {}) {
  const body = JSON.stringify(obj);
  res.writeHead(status, { "content-type": "application/json", "content-length": Buffer.byteLength(body), ...headers });
  res.end(body);
}

function anthropicError(res, status, type, message) {
  send(res, status, { type: "error", error: { type, message } });
}

function readBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    req.on("data", (c) => chunks.push(c));
    req.on("end", () => resolve(Buffer.concat(chunks).toString("utf8")));
    req.on("error", reject);
  });
}

function tokenOf(req) {
  const auth = req.headers["authorization"];
  if (auth?.toLowerCase().startsWith("bearer ")) return auth.slice(7).trim();
  return req.headers["x-api-key"] ?? null;
}

function safeEqual(a, b) {
  const x = Buffer.from(String(a ?? "")), y = Buffer.from(String(b ?? ""));
  return x.length === y.length && crypto.timingSafeEqual(x, y);
}

function lastUserText(messages = []) {
  for (let i = messages.length - 1; i >= 0; i--) {
    const m = messages[i];
    if (m.role !== "user") continue;
    if (typeof m.content === "string") return { text: m.content, toolResult: null };
    const blocks = Array.isArray(m.content) ? m.content : [];
    const tr = blocks.find((b) => b.type === "tool_result");
    const text = blocks.filter((b) => b.type === "text").map((b) => b.text).join("\n");
    return { text, toolResult: tr ?? null };
  }
  return { text: "", toolResult: null };
}

function toolResultText(tr) {
  if (!tr) return "";
  if (typeof tr.content === "string") return tr.content;
  return (tr.content ?? []).filter((b) => b.type === "text").map((b) => b.text).join("\n");
}

function planReply(wsId, body, mapped) {
  const { text, toolResult } = lastUserText(body.messages);
  const tag = `[mock ${wsId} | ${body.model} -> ${mapped.upstream}${mapped.via ? ` (${mapped.via})` : ""}]`;
  if (toolResult) {
    return { blocks: [{ type: "text", text: `${tag} tool result received:\n${toolResultText(toolResult).slice(0, 400)}` }], stop: "end_turn" };
  }
  if (text.includes("MOCK_TOOL")) {
    const tools = body.tools ?? [];
    const tool = tools.find((t) => ["Bash", "PowerShell"].includes(t.name)) ?? tools.find((t) => /bash|powershell|shell/i.test(t.name ?? ""));
    if (tool) {
      const command = /powershell/i.test(tool.name) ? "Write-Output 'hello from mock tool'" : "echo hello from mock tool";
      return {
        blocks: [
          { type: "text", text: `${tag} calling ${tool.name}` },
          { type: "tool_use", id: "toolu_mock_" + crypto.randomBytes(6).toString("hex"), name: tool.name, input: { command, description: "Mock tool call" } },
        ],
        stop: "tool_use",
      };
    }
  }
  const preview = text.replace(/\s+/g, " ").slice(0, 160);
  return { blocks: [{ type: "text", text: `${tag} you said: ${preview || "(no text)"}` }], stop: "end_turn" };
}

function estimateTokens(body) {
  return Math.max(1, Math.ceil(JSON.stringify(body.messages ?? []).length / 4) + Math.ceil(JSON.stringify(body.system ?? "").length / 4));
}

function writeSse(res, event, data) {
  res.write(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`);
}

async function streamReply(res, body, plan) {
  res.writeHead(200, { "content-type": "text/event-stream", "cache-control": "no-cache", connection: "keep-alive" });
  const id = "msg_mock_" + crypto.randomBytes(8).toString("hex");
  const inTok = estimateTokens(body);
  // Response carries the CLIENT's model id (alias), never the upstream name.
  writeSse(res, "message_start", { type: "message_start", message: { id, type: "message", role: "assistant", model: body.model, content: [], stop_reason: null, stop_sequence: null, usage: { input_tokens: inTok, output_tokens: 1 } } });
  writeSse(res, "ping", { type: "ping" });
  let outTok = 0;
  for (const [index, block] of plan.blocks.entries()) {
    if (block.type === "text") {
      writeSse(res, "content_block_start", { type: "content_block_start", index, content_block: { type: "text", text: "" } });
      for (const piece of block.text.match(/.{1,24}/gs) ?? [""]) {
        writeSse(res, "content_block_delta", { type: "content_block_delta", index, delta: { type: "text_delta", text: piece } });
        outTok += Math.ceil(piece.length / 4);
        await new Promise((r) => setTimeout(r, 15));
      }
    } else {
      writeSse(res, "content_block_start", { type: "content_block_start", index, content_block: { type: "tool_use", id: block.id, name: block.name, input: {} } });
      writeSse(res, "content_block_delta", { type: "content_block_delta", index, delta: { type: "input_json_delta", partial_json: JSON.stringify(block.input) } });
      outTok += 20;
    }
    writeSse(res, "content_block_stop", { type: "content_block_stop", index });
  }
  writeSse(res, "message_delta", { type: "message_delta", delta: { stop_reason: plan.stop, stop_sequence: null }, usage: { output_tokens: outTok } });
  writeSse(res, "message_stop", { type: "message_stop" });
  res.end();
}

function jsonReply(res, body, plan) {
  send(res, 200, {
    id: "msg_mock_" + crypto.randomBytes(8).toString("hex"),
    type: "message", role: "assistant", model: body.model,
    content: plan.blocks, stop_reason: plan.stop, stop_sequence: null,
    usage: { input_tokens: estimateTokens(body), output_tokens: 20 },
  });
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, "http://localhost");
  const host = (req.headers.host ?? "").replace(/:\d+$/, "");
  const m = url.pathname.match(/^\/ws\/([^/]+)(\/.*)?$/);
  const wsId = m?.[1];
  const sub = m?.[2] ?? "/";
  const ws = wsId ? config.workspaces?.[wsId] : undefined;
  const base = {
    method: req.method, path: url.pathname, query: url.search || undefined, ws: wsId,
    ua: req.headers["user-agent"], xApp: req.headers["x-app"], beta: req.headers["anthropic-beta"], version: req.headers["anthropic-version"],
  };

  if (!["127.0.0.1", "localhost", "[::1]"].includes(host)) { log({ ...base, status: 403, note: "bad host" }); return anthropicError(res, 403, "permission_error", "host not allowed"); }
  if (!ws) { log({ ...base, status: 404, note: "unknown workspace or path" }); return anthropicError(res, 404, "not_found_error", `unknown path ${url.pathname}`); }
  // Desktop probes <base>/api/hello without credentials (connectivity check): answer it, no auth.
  if (/^\/api\/hello\/?$/.test(sub) && (req.method === "HEAD" || req.method === "GET")) {
    log({ ...base, status: 200, kind: "hello" });
    res.writeHead(200, { "content-type": "application/json" });
    return res.end(req.method === "HEAD" ? undefined : JSON.stringify({ message: "hello" }));
  }
  const authOk = safeEqual(tokenOf(req), ws.token);
  if (!authOk) { log({ ...base, status: 401, note: "bad token" }); return anthropicError(res, 401, "authentication_error", "invalid workspace token"); }

  try {
    if (req.method === "GET" && /^\/v1\/models\/?$/.test(sub)) {
      const data = Object.entries(ws.routes ?? {}).map(([id, r]) => ({ type: "model", id, display_name: r.label ?? id, created_at: "2026-01-01T00:00:00Z" }));
      log({ ...base, status: 200, kind: "models", count: data.length });
      return send(res, 200, { data, has_more: false, first_id: data[0]?.id ?? null, last_id: data.at(-1)?.id ?? null });
    }
    if (req.method === "GET" && /^\/v1\/models\/(.+)$/.test(sub)) {
      const id = decodeURIComponent(sub.match(/^\/v1\/models\/(.+)$/)[1]);
      const r = ws.routes?.[id];
      log({ ...base, status: r ? 200 : 404, kind: "model" });
      return r ? send(res, 200, { type: "model", id, display_name: r.label ?? id, created_at: "2026-01-01T00:00:00Z" }) : anthropicError(res, 404, "not_found_error", `model ${id}`);
    }
    if (req.method === "POST" && /^\/v1\/messages\/count_tokens\/?$/.test(sub)) {
      const body = JSON.parse(await readBody(req) || "{}");
      log({ ...base, status: 200, kind: "count_tokens", model: body.model });
      return send(res, 200, { input_tokens: estimateTokens(body) });
    }
    if (req.method === "POST" && /^\/v1\/messages\/?$/.test(sub)) {
      const raw = await readBody(req);
      const body = JSON.parse(raw || "{}");
      const mapped = mapModel(ws, body.model);
      const summary = {
        kind: "messages", model: body.model, upstream: mapped?.upstream ?? null, via: mapped?.via, stream: !!body.stream,
        maxTokens: body.max_tokens, thinking: body.thinking?.type, tools: (body.tools ?? []).length,
        toolNames: (body.tools ?? []).map((t) => t.name ?? `${t.type ?? "?"}:${Object.keys(t).join("|")}`), msgs: (body.messages ?? []).length, bytes: raw.length,
        lastUser: lastUserText(body.messages).text.replace(/\s+/g, " ").slice(0, 120),
      };
      if (!mapped) { log({ ...base, ...summary, status: 400 }); return anthropicError(res, 400, "invalid_request_error", `no route for model ${body.model}`); }
      const plan = planReply(wsId, body, mapped);
      log({ ...base, ...summary, status: 200, stop: plan.stop });
      return body.stream ? streamReply(res, body, plan) : jsonReply(res, body, plan);
    }
    log({ ...base, status: 404, note: "unhandled" });
    return anthropicError(res, 404, "not_found_error", `unhandled ${req.method} ${sub}`);
  } catch (e) {
    log({ ...base, status: 500, error: e.message });
    if (!res.headersSent) anthropicError(res, 500, "api_error", e.message); else res.end();
  }
});

const port = config.port ?? 15731;
server.listen(port, "127.0.0.1", () => console.log(`[mock] listening on http://127.0.0.1:${port}  config=${configPath}  log=${logPath}`));
