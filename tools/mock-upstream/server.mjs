// Mock Anthropic-compatible UPSTREAM provider for verifying the real AgentDock gateway without provider keys.
// (spike/mock-gateway/server.mjs mimicked the gateway itself; this one sits *behind* it.)
//
//   node tools/mock-upstream/server.mjs [port=15800] [apiKey=mock-upstream-key] [name=up]
//
// - POST /v1/messages (JSON + SSE), POST /v1/messages/count_tokens, GET /v1/models
// - Requires x-api-key or Bearer == apiKey (so the gateway must inject the provider key)
// - Replies "[upstream <name> | model=<received model>] you said: …" so the mapped upstream model is visible in the UI
// - "MOCK_TOOL" in the last user text + a shell tool offered → one tool_use, then a reply quoting the tool_result
// - If the request (system or the memory reminder) contains AGENTDOCK_MD_MARKER_<x>, the reply says "claude.md marker: <x>"
// - Appends one summary line per request to upstream-requests.jsonl in the CWD (no keys, no bodies)
import http from "node:http";
import fs from "node:fs";
import crypto from "node:crypto";

const port = Number(process.argv[2] ?? 15800);
const apiKey = process.argv[3] ?? "mock-upstream-key";
const name = process.argv[4] ?? "up";
const logPath = "upstream-requests.jsonl";

const log = (e) => fs.appendFileSync(logPath, JSON.stringify({ ts: new Date().toISOString(), ...e }) + "\n");
const send = (res, status, obj) => {
  const body = JSON.stringify(obj);
  res.writeHead(status, { "content-type": "application/json", "content-length": Buffer.byteLength(body), "request-id": "req_mock_" + crypto.randomBytes(4).toString("hex") });
  res.end(body);
};
const readBody = (req) => new Promise((ok, fail) => { const c = []; req.on("data", (d) => c.push(d)); req.on("end", () => ok(Buffer.concat(c).toString("utf8"))); req.on("error", fail); });

function presented(req) {
  const a = req.headers["authorization"];
  if (a?.toLowerCase().startsWith("bearer ")) return a.slice(7).trim();
  return req.headers["x-api-key"] ?? null;
}

function systemText(body) {
  const s = body.system;
  if (!s) return "";
  if (typeof s === "string") return s;
  return s.map((b) => b.text ?? "").join("\n");
}

function lastUser(messages = []) {
  for (let i = messages.length - 1; i >= 0; i--) {
    const m = messages[i];
    if (m.role !== "user") continue;
    if (typeof m.content === "string") return { text: m.content, tr: null };
    const blocks = Array.isArray(m.content) ? m.content : [];
    return { text: blocks.filter((b) => b.type === "text").map((b) => b.text).join("\n"), tr: blocks.find((b) => b.type === "tool_result") ?? null };
  }
  return { text: "", tr: null };
}

function plan(body) {
  const { text, tr } = lastUser(body.messages);
  const marker = (JSON.stringify(body).match(/AGENTDOCK_MD_MARKER_(\w+)/) ?? [])[1];
  const tag = `[upstream ${name} | model=${body.model}${marker ? ` | claude.md marker: ${marker}` : ""}]`;
  if (tr) {
    const out = typeof tr.content === "string" ? tr.content : (tr.content ?? []).filter((b) => b.type === "text").map((b) => b.text).join("\n");
    return { blocks: [{ type: "text", text: `${tag} tool result received:\n${out.slice(0, 400)}` }], stop: "end_turn" };
  }
  if (text.includes("MOCK_TOOL")) {
    const tools = body.tools ?? [];
    const tool = tools.find((t) => ["Bash", "PowerShell"].includes(t.name)) ?? tools.find((t) => /bash|powershell|shell/i.test(t.name ?? ""));
    if (tool) {
      const command = /powershell/i.test(tool.name) ? "Write-Output 'hello from mock tool'" : "echo hello from mock tool";
      return { blocks: [{ type: "text", text: `${tag} calling ${tool.name}` }, { type: "tool_use", id: "toolu_mock_" + crypto.randomBytes(6).toString("hex"), name: tool.name, input: { command, description: "Mock tool call" } }], stop: "tool_use" };
    }
  }
  return { blocks: [{ type: "text", text: `${tag} you said: ${text.replace(/\s+/g, " ").slice(0, 160) || "(no text)"}` }], stop: "end_turn" };
}

const est = (b) => Math.max(1, Math.ceil(JSON.stringify(b.messages ?? []).length / 4));
const sse = (res, ev, data) => res.write(`event: ${ev}\ndata: ${JSON.stringify(data)}\n\n`);

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, "http://localhost");
  const p = url.pathname.replace(/\/+$/, "");
  const ok = presented(req) === apiKey;
  const base = { method: req.method, path: p, auth: ok, beta: req.headers["anthropic-beta"], ua: req.headers["user-agent"] };
  if (!ok) { log({ ...base, status: 401 }); return send(res, 401, { type: "error", error: { type: "authentication_error", message: "bad upstream key" } }); }
  try {
    if (req.method === "GET" && p === "/v1/models") return send(res, 200, { data: [], has_more: false });
    if (req.method === "POST" && p === "/v1/messages/count_tokens") {
      const b = JSON.parse((await readBody(req)) || "{}");
      log({ ...base, kind: "count_tokens", model: b.model, status: 200 });
      return send(res, 200, { input_tokens: est(b) });
    }
    if (req.method === "POST" && p === "/v1/messages") {
      const b = JSON.parse((await readBody(req)) || "{}");
      const pl = plan(b);
      if (process.env.MOCK_DUMP) fs.writeFileSync("last-request.json", JSON.stringify(b, null, 2)); // debugging only, local file
      const marker = (JSON.stringify(b).match(/AGENTDOCK_MD_MARKER_(\w+)/) ?? [])[1] ?? null;
      log({ ...base, kind: "messages", model: b.model, stream: !!b.stream, tools: (b.tools ?? []).length, mdMarker: marker, lastUser: lastUser(b.messages).text.replace(/\s+/g, " ").slice(0, 100), stop: pl.stop, status: 200 });
      const id = "msg_mock_" + crypto.randomBytes(8).toString("hex");
      if (!b.stream) {
        return send(res, 200, { id, type: "message", role: "assistant", model: b.model, content: pl.blocks, stop_reason: pl.stop, stop_sequence: null, usage: { input_tokens: est(b), output_tokens: 20 } });
      }
      res.writeHead(200, { "content-type": "text/event-stream", "cache-control": "no-cache" });
      sse(res, "message_start", { type: "message_start", message: { id, type: "message", role: "assistant", model: b.model, content: [], stop_reason: null, stop_sequence: null, usage: { input_tokens: est(b), output_tokens: 1 } } });
      sse(res, "ping", { type: "ping" });
      let out = 0;
      for (const [index, block] of pl.blocks.entries()) {
        if (block.type === "text") {
          sse(res, "content_block_start", { type: "content_block_start", index, content_block: { type: "text", text: "" } });
          for (const piece of block.text.match(/.{1,24}/gs) ?? [""]) {
            sse(res, "content_block_delta", { type: "content_block_delta", index, delta: { type: "text_delta", text: piece } });
            out += Math.ceil(piece.length / 4);
            await new Promise((r) => setTimeout(r, 10));
          }
        } else {
          sse(res, "content_block_start", { type: "content_block_start", index, content_block: { type: "tool_use", id: block.id, name: block.name, input: {} } });
          sse(res, "content_block_delta", { type: "content_block_delta", index, delta: { type: "input_json_delta", partial_json: JSON.stringify(block.input) } });
          out += 20;
        }
        sse(res, "content_block_stop", { type: "content_block_stop", index });
      }
      sse(res, "message_delta", { type: "message_delta", delta: { stop_reason: pl.stop, stop_sequence: null }, usage: { output_tokens: out } });
      sse(res, "message_stop", { type: "message_stop" });
      return res.end();
    }
    log({ ...base, status: 404 });
    send(res, 404, { type: "error", error: { type: "not_found_error", message: p } });
  } catch (e) {
    log({ ...base, status: 500, error: e.message });
    if (!res.headersSent) send(res, 500, { type: "error", error: { type: "api_error", message: e.message } }); else res.end();
  }
});
server.listen(port, "127.0.0.1", () => console.log(`[mock-upstream ${name}] http://127.0.0.1:${port}  key=${apiKey === "mock-upstream-key" ? "(default)" : "(custom)"}`));
