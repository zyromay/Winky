import { createServer } from "node:http";
import { performance } from "node:perf_hooks";
import { mkdir, readFile, rename, writeFile } from "node:fs/promises";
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
// LEGACY_BETA=1 also counts the 1.0.0 beta (routes without /v2/, no consent prompt). Turn it off when 1.0.1 ships.
const legacyBeta = process.env.LEGACY_BETA === "1";
const presenceRoute = legacyBeta ? /^(?:\/v2)?\/presence\/([0-9a-f]{32})$/ : /^\/v2\/presence\/([0-9a-f]{32})$/;

// Only these keys are accepted, so the public numbers can't be filled with arbitrary data.
const tools = ["compress", "convert", "upscale", "background", "download"];
const kinds = ["photo", "video", "audio"];
const maxCountPerEvent = 50;
const monthMs = 30 * 24 * 3600_000;
const bucket = time => Math.floor(time / 300_000) * 300_000;
const totals = await loadTotals();
// App openings per day (Italian time): only a number. A code that is not online right now counts once,
// so reopening or waking the PC counts again. No code is kept beyond the live session.
const romeDay = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Rome" });
const startedAt = performance.now(); // after a restart, copies already open come back: not new openings
let dirty = true;

// buckets: photos per five minutes. fileBuckets: every saved file (photo, video or audio) per five minutes.
async function loadTotals() {
  const state = { buckets: {}, fileBuckets: {}, opens: {}, tools: Object.fromEntries(tools.map(t => [t, Object.fromEntries(kinds.map(k => [k, 0]))])) };
  try {
    const saved = JSON.parse(await readFile(totalsFile, "utf8"));
    for (const t of tools) for (const k of kinds) state.tools[t][k] = Number(saved.tools?.[t]?.[k]) || 0;
    state.opens = saved.opens ?? {};
    if (saved.buckets) {
      state.buckets = saved.buckets;
      // Files missing from older data: start from the photos, the only kind those versions kept per period.
      state.fileBuckets = saved.fileBuckets ?? { ...saved.buckets };
    }
    else {
      // Migrate only the rolling window. All-time totals already include beta saves.
      let legacy = "";
      try { legacy = await readFile(eventsFile, "utf8"); }
      catch (error) { if (error.code !== "ENOENT") throw error; }
      for (const line of legacy.split("\n").filter(Boolean)) {
        const e = JSON.parse(line);
        const key = bucket(Date.parse(e.time));
        if (!(key >= Date.now() - monthMs) || !kinds.includes(e.kind)) continue;
        state.fileBuckets[key] = (state.fileBuckets[key] || 0) + e.count;
        if (e.kind === "photo") state.buckets[key] = (state.buckets[key] || 0) + e.count;
      }
    }
  } catch (error) { if (error.code !== "ENOENT") throw error; }
  return state;
}

function prune() {
  const cutoff = Date.now() - monthMs;
  for (const map of [totals.buckets, totals.fileBuckets])
    for (const key of Object.keys(map))
      if (Number(key) < cutoff) { delete map[key]; dirty = true; }
}

function since(map, ms) {
  const from = Date.now() - ms;
  let total = 0;
  for (const [key, count] of Object.entries(map)) if (Number(key) >= from) total += count;
  return total;
}

function add(map, count) {
  const key = bucket(Date.now());
  map[key] = (map[key] || 0) + count;
}

// Writes run one after another, so two events never race on the temporary file.
let writing = Promise.resolve();
function saveTotals() {
  writing = writing.catch(() => { dirty = true; }).then(async () => {
    if (!dirty) return;
    dirty = false;
    const temporary = `${totalsFile}.tmp`;
    await writeFile(temporary, JSON.stringify(totals));
    await rename(temporary, totalsFile);
  });
  return writing;
}

// photos/photosBy stay for the 1.0.0 beta and older pages; files/filesBy count every saved photo, video and audio.
function summary() {
  const sum = kind => tools.reduce((all, t) => all + totals.tools[t][kind], 0);
  const periods = (map, all) => ({ hour: since(map, 3600_000), day: since(map, 24 * 3600_000), month: since(map, monthMs), all });
  const photos = periods(totals.buckets, sum("photo"));
  const files = periods(totals.fileBuckets, kinds.reduce((all, k) => all + sum(k), 0));
  return { online: sessions.size, files: files.all, filesBy: files, photos: photos.all, photosBy: photos, videos: sum("video"), audio: sum("audio") };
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
    const known = sessions.delete(session);
    if (!known && sessions.size >= sessionLimit) return send(response, 503, "");
    if (!known && now - startedAt > lifetimeMs) {
      const day = romeDay.format(Date.now());
      totals.opens[day] = (totals.opens[day] || 0) + 1;
      dirty = true;
    }
    sessions.set(session, now + lifetimeMs);
    return send(response, 200, String(sessions.size));
  }

  if (url.pathname === "/events" && request.method === "POST" && !legacyBeta) return send(response, 400, "");
  if ((url.pathname === "/v2/events" || url.pathname === "/events") && request.method === "POST") {
    if (!allowed(request)) return send(response, 429, "");
    let event;
    try { event = JSON.parse(await readBody(request)); } catch { return send(response, 400, ""); }
    const count = event?.count ?? 1;
    if (!tools.includes(event?.tool) || !kinds.includes(event?.kind) ||
        !Number.isInteger(count) || count < 1 || count > maxCountPerEvent) return send(response, 400, "");
    totals.tools[event.tool][event.kind] += count;
    dirty = true;
    add(totals.fileBuckets, count);
    if (event.kind === "photo") add(totals.buckets, count);
    await saveTotals();
    return send(response, 204, "");
  }

  // For the private dashboard only: requests coming through the public proxy carry X-Forwarded-For.
  if (request.method === "GET" && url.pathname === "/daily" && !request.headers["x-forwarded-for"]) {
    const days = {};
    const day = key => (days[key] ??= { opens: 0, files: 0 });
    for (const [key, count] of Object.entries(totals.opens)) day(key).opens = count;
    for (const [key, count] of Object.entries(totals.fileBuckets)) day(romeDay.format(Number(key))).files += count;
    return send(response, 200, days);
  }

  if (request.method === "GET" && url.pathname === "/stats") {
    expireSessions(performance.now());
    return send(response, 200, summary(), { "Access-Control-Allow-Origin": "*" });
  }

  send(response, 404, "");
}

await mkdir(dataDir, { recursive: true });
prune();
await saveTotals();
setInterval(() => { prune(); saveTotals().catch(console.error); }, 300_000).unref();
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
