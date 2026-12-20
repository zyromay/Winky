# Winky community counters

Run `node server.mjs` behind HTTPS with writable `DATA_DIR`. The app requests opt-in before reporting. A route version separates older builds. It does not authenticate consent.

- PUT /v2/presence/{32 lowercase hex digits} renews an in-memory session for 90 seconds. No identifier goes into event counts.
- POST /v2/events accepts tool, kind and count (1–50). The limiter clears addresses every minute.
- `LEGACY_BETA=1` also accepts the beta routes without `/v2/` (`/presence/…`, `/events`). On the VPS it is set in `/etc/systemd/system/winky-service.service.d/legacy-beta.conf`: delete that file, `systemctl daemon-reload` and restart when 1.0.1 ships.
- GET /stats returns aggregate numbers only: `files`/`filesBy` (photos, videos and audio, shown on the site and in Settings) and `photos`/`photosBy` (kept for the 1.0.0 beta). Period windows use five-minute buckets, pruned at startup and every five minutes after 30 days. Cumulative counts by tool and kind have no expiry.
- Legacy writes are refused. No event feed. When upgrading, check totals.json for buckets before restricting and retiring the former events.jsonl. Exclude request paths from proxy logs and review backup retention.

Use a separate temporary DATA_DIR and PORT for tests.
