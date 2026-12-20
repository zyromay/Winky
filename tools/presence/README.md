# Winky community service

One small Node service behind the switch "Share anonymous usage" (Settings → Community). It is on by default. Turn it off and select Apply to stop sharing.

## What the app sends
- `PUT /presence/{random code}` every 30 seconds while Winky runs (also in the tray). The code changes at every start and expires after 90 seconds. The reply is the number of copies online.
- `POST /events` after each processed file, with a JSON body such as `{"tool":"upscale","kind":"photo","count":1}`. Tools: `compress`, `convert`, `upscale`, `background`, `download`. Kinds: `photo`, `video`, `audio`. Anything else is refused. File names, files and account details are never sent.

## Public API (CORS open, cached 15 s)
- `GET /stats`: `{ online, photos, videos, audio, byTool, tools, since }`. `photos` is the number shown on the site and in Settings.
- `GET /events?limit=100`: the latest events, newest first, each with `time`, `tool`, `kind`, `count`. At most 500.

## Storage
`DATA_DIR/totals.json` holds the totals and is rewritten atomically after every event. `DATA_DIR/events.jsonl` keeps one line per event. Presence lives in memory only. No IP addresses are stored: the per-address limit of 120 events a minute is kept in memory and reset every minute.

## Running
- Local: `node tools/presence/server.mjs` on `127.0.0.1:8787`. Build a test app with `-p:WinkyServiceUrl=http://127.0.0.1:8787/`.
- Production: the app and the site use `https://130-61-139-232.sslip.io/`, set as the default `WinkyServiceUrl` in `Winky.csproj`. On the server the service runs as `winky-service.service` (user `winky`, data in `/var/lib/winky-service`) behind Caddy (`caddy.service`, `/etc/caddy/Caddyfile`). Caddy takes its certificate on port 443 only (TLS-ALPN), so port 80 stays free for other services.

The numbers are unauthenticated and approximate: they count only people who opted in and can be inflated by someone sending fake events. They are fine for a public counter, not for billing.
