import { createServer } from "node:http";
import { performance } from "node:perf_hooks";
import { appendFile, mkdir, readFile, rename, writeFile } from "node:fs/promises";
import { join } from "node:path";

// Winky community service: live presence, processed-file events and public totals.
// No file names, IP addresses or account data are ever stored.
const port = Number(process.env.PORT ?? 8787);
const host = process.env.HOST ?? "127.0.0.1";
const dataDir = process.env.DATA_DIR ?? join(process.cwd(), "data");
const totalsFile = join(dataDir, "totals.json");
const eventsFile = join(dataDir, "events.jsonl");

const lifetimeMs = Number(process.env.PRESENCE_LIFETIME_MS ?? 90_000); // shorter only for local demos
const sessionLimit = 20_000;
const sessions = new Map();
const presenceRoute = /^\/presence\/([0-9a-f]{32})$/;

// Only these keys are accepted, so the public numbers can't be filled with arbitrary data.
const tools = ["compress", "convert", "upscale", "background", "download"];
const kinds = ["photo", "video", "audio"];
const maxCountPerEvent = 50;
const recentLimit = 500;

// Photos of the last 30 days, oldest first, for the hour / 24 h / 30 days totals: [time in ms, count].
const monthMs = 30 * 24 * 3600_000;
const photoLog = [];

const totals = await loadTotals();
const recent = await loadRecent();
let dirty = false;

async function loadTotals() {
  const empty = { since: new Date().toISOString(), tools: Object.fromEntries(tools.map(t => [t, Object.fromEntries(kinds.map(k => [k, 0]))])) };
  try {
    const saved = JSON.parse(await readFile(totalsFile, "utf8"));
    for (const t of tools) for (const k of kinds) empty.tools[t][k] = Number(saved.tools?.[t]?.[k]) || 0;
    empty.since = saved.since ?? empty.since;
  } catch { /* first start */ }
  return empty;
}

async function loadRecent() {
  try {
    const events = (await readFile(eventsFile, "utf8")).trim().split("\n").filter(Boolean).map(line => JSON.parse(line));
    const since = Date.now() - monthMs;
    for (const e of events)
      if (e.kind === "photo" && Date.parse(e.time) >= since) photoLog.push([Date.parse(e.time), e.count]);
    return events.slice(-recentLimit);
  } catch { return []; }
}

function photosSince(ms) {
  const from = Date.now() - ms;
  while (photoLog.length && photoLog[0][0] < Date.now() - monthMs) photoLog.shift();
  let total = 0;
  for (let i = photoLog.length - 1; i >= 0 && photoLog[i][0] >= from; i--) total += photoLog[i][1];
  return total;
}

// Writes run one after another, so two events never race on the temporary file.
let writing = Promise.resolve();
function saveTotals() {
  writing = writing.then(async () => {
    if (!dirty) return;
    dirty = false;
    const temporary = `${totalsFile}.tmp`;
    await writeFile(temporary, JSON.stringify(totals));
    await rename(temporary, totalsFile);
  });
  return writing;
}

function summary() {
  const sum = kind => tools.reduce((all, t) => all + totals.tools[t][kind], 0);
  const byTool = Object.fromEntries(tools.map(t => [t, kinds.reduce((all, k) => all + totals.tools[t][k], 0)]));
  const photos = { hour: photosSince(3600_000), day: photosSince(24 * 3600_000), month: photosSince(monthMs), all: sum("photo") };
  return { online: sessions.size, photos: photos.all, photosBy: photos, videos: sum("video"), audio: sum("audio"), byTool, tools: totals.tools, since: totals.since };
}

function expireSessions(now) {
  // Renewals move to the end, so the first live entry ends the scan.
  for (const [id, expires] of sessions) {
    if (expires > now) break;
    sessions.delete(id);
  }
}

// Per-address limit kept in memory only, reset every minute.
const perMinute = new Map();
function allowed(request) {
  const forwarded = request.socket.remoteAddress?.endsWith("127.0.0.1") ? request.headers["x-forwarded-for"]?.split(",")[0].trim() : null;
  const address = forwarded || request.socket.remoteAddress || "?";
  const used = (perMinute.get(address) ?? 0) + 1;
  perMinute.set(address, used);
  return used <= 120;
}

setInterval(() => expireSessions(performance.now()), 30_000).unref();
setInterval(() => perMinute.clear(), 60_000).unref();

function readBody(request) {
  return new Promise((resolve, reject) => {
    let size = 0;
    const chunks = [];
    request.on("data", chunk => {
      size += chunk.length;
      if (size > 1024) { reject(new Error("too large")); request.destroy(); }
      else chunks.push(chunk);
    });
    request.on("end", () => resolve(Buffer.concat(chunks).toString("utf8")));
    request.on("error", reject);
  });
}

function send(response, status, body, extra = {}) {
  const json = typeof body !== "string";
  response.writeHead(status, {
    "Content-Type": json ? "application/json; charset=utf-8" : "text/plain; charset=utf-8",
    ...extra
  }).end(json ? JSON.stringify(body) : body);
}

async function handle(request, response) {
  response.setHeader("Cache-Control", "no-store");
  const url = new URL(request.url, "http://local");

  const session = presenceRoute.exec(url.pathname)?.[1];
  if (session) {
    if (request.method !== "PUT") return send(response, 405, "", { Allow: "PUT" });
    if (Number(request.headers["content-length"] ?? 0) !== 0) return send(response, 400, "", { Connection: "close" });
    const now = performance.now();
    expireSessions(now);
    if (!sessions.delete(session) && sessions.size >= sessionLimit) return send(response, 503, "");
    sessions.set(session, now + lifetimeMs);
    return send(response, 200, String(sessions.size));
  }

  if (url.pathname === "/events" && request.method === "POST") {
    if (!allowed(request)) return send(response, 429, "");
    let event;
    try { event = JSON.parse(await readBody(request)); } catch { return send(response, 400, ""); }
    const count = event?.count ?? 1;
    if (!tools.includes(event?.tool) || !kinds.includes(event?.kind) ||
        !Number.isInteger(count) || count < 1 || count > maxCountPerEvent) return send(response, 400, "");
    totals.tools[event.tool][event.kind] += count;
    dirty = true;
    const entry = { time: new Date().toISOString(), tool: event.tool, kind: event.kind, count };
    recent.push(entry);
    if (entry.kind === "photo") photoLog.push([Date.parse(entry.time), count]);
    if (recent.length > recentLimit) recent.shift();
    await appendFile(eventsFile, JSON.stringify(entry) + "\n");
    await saveTotals();
    return send(response, 204, "");
  }

  if (request.method === "GET" && (url.pathname === "/stats" || url.pathname === "/events")) {
    const headers = { "Access-Control-Allow-Origin": "*", "Cache-Control": "public, max-age=15" };
    if (url.pathname === "/stats") return send(response, 200, summary(), headers);
    const limit = Math.min(Math.max(Number(url.searchParams.get("limit")) || 100, 1), recentLimit);
    return send(response, 200, recent.slice(-limit).reverse(), headers);
  }

  send(response, 404, "");
}

await mkdir(dataDir, { recursive: true });
const server = createServer({ requestTimeout: 10_000 }, (request, response) =>
  handle(request, response).catch(error => { console.error(error); if (!response.headersSent) send(response, 500, ""); }));

async function stop() {
  dirty = true;
  await saveTotals().catch(() => {});
  process.exit(0);
}
process.on("SIGTERM", stop);
process.on("SIGINT", stop);

server.listen(port, host, () => console.log(`Winky service listening on ${host}:${server.address().port}, data in ${dataDir}`));
