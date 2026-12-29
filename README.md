# VPN Subscription Updater

This project downloads VPN subscription URLs from `urls.txt`, parses valid configs, validates the servers, and writes the final healthy results to `my-sub.txt`.

## What it does

- Reads all subscription URLs from `urls.txt`
- Discovers additional public GitHub repositories and searches indexed code for supported VPN links; candidate files are fetched and fed through the same parser and health checks
- Downloads and parses subscription content
- Extracts VLESS (including `nm-vless`), VMess, Trojan, Shadowsocks, Hysteria/Hysteria2, TUIC, AnyTLS, SOCKS, NaiveProxy, and complete WireGuard/WARP links; SSR is supported only for the compatible `origin`/`plain` variant
- Validates each server directly through Xray or sing-box; it does not use TCP as a health precheck
- Measures VPN RTT through a local SOCKS proxy
- Removes duplicate and invalid entries
- Sends healthy configs to Telegram in length-bounded batches, keeps each config tracked while it remains healthy, and removes or edits its containing message after a later health check
- Publishes config names and links in length-bounded messages, alongside the summary and subscription files; it does not post a separate names-only server list
- Writes:
  - `my-sub.txt` → Base64 final subscription
  - `valid-servers.txt` → identical Base64 subscription content for compatibility with existing links

## Requirements

- .NET 10 SDK
- Xray and sing-box binaries installed (required to validate their supported protocols)

## Run locally

```bash
dotnet run
```

## GitHub Actions

The workflow in `.github/workflows/Update.yaml`:

- installs Xray
- runs the updater with bounded concurrency, health-checks up to `VPN_HEALTH_CHECK_MAX_NODES` unique nodes (default 1,000,000), and uses a configurable internal budget (default 350 minutes)
- commits subscription outputs when at least 95% of configured sources succeed and output-quality checks pass; failed-source retry state can be committed separately
- searches GitHub on each run; repository search works without a token, while code search requires the optional `GH_SEARCH_TOKEN` Actions secret
- runs every six hours, after commits to `main`, or on demand through `workflow_dispatch`
- persists failed-source retry state in `failed-sources.json`; incomplete runs retain the last valid subscription files
- writes the latest GitHub candidates to `github-discovered-sources.txt`, up to 5,000 parsed configs to `github-discovered-configs.txt`, and source failures with their URLs to `source-failures.csv`; Actions commits these reports even when the healthy-node gate rejects publication
- comments configured sources out of `urls.txt` after at least four permanent/invalid-content failures; transient timeouts and network errors are not automatically disabled

### Telegram setup

Automatic publishing is enabled when these repository Actions secrets are configured:

- `TELEGRAM_BOT_TOKEN` → bot token from BotFather
- `TELEGRAM_CHAT_ID` → public channel username such as `@vpn_free_iranin`, or the numeric chat ID for a private channel

Add them under **GitHub repository → Settings → Secrets and variables → Actions → New repository secret**. Do not put the bot token in source files, `appsettings.json`, workflow YAML, or commit history; a private repository is not a substitute for a secret store. Add the bot to the channel as an administrator with permission to post and delete messages. Each scheduled or manually dispatched workflow run validates the nodes and synchronizes the channel: only newly healthy configs are posted in compact name-and-link batches, configs already in the channel are not reposted, and configs that fail validation in a later run are removed from their message or deleted when no configs remain in it. The previous run's summary and subscription files are replaced only after all configured sources are collected and the healthy-node quality check passes; incomplete or unexpectedly degraded runs preserve the previous output and channel messages.

To enable GitHub code search, add `GH_SEARCH_TOKEN` as an Actions secret. A token is optional: without it, repository search still discovers candidate repositories, but code search is skipped. Use a read-only token, keep it in Actions secrets, and never commit it. Discovery is bounded to recent search results, at most 15 repositories and 100 candidate files per run; discovered sources are best-effort and do not weaken the coverage gate for the manually configured sources.

The updater's health-check settings can be changed under **Settings → Secrets and variables → Actions → Variables**:

- `VPN_HEALTH_CHECK_MAX_NODES` → optional maximum unique nodes checked in one run (default `2147483647`, supported range `1`–`2147483647`). By default, every unique extracted config is checked; set a lower Actions variable only when you intentionally want a cap.
- `VPN_RUN_BUDGET_MINUTES` → internal run budget (default `350`, maximum `350`).
- `VPN_HEALTH_CONCURRENCY` → parallel health checks (default `32`, maximum `64`).

The workflow gives the job a six-hour timeout. GitHub-hosted jobs cannot be configured for eight hours; scans that cannot finish within six hours need a self-hosted runner or work split across multiple jobs/runs. If the node count exceeds the configured cap or the run budget expires, the updater reports an incomplete health scan and preserves the previous subscription.

All health checks run through the protocol client directly; TCP is not used as a precheck or pass/fail gate. Normal scheduled and push-triggered runs check every unique extracted config by default. For an intentionally bounded diagnostic run, manually start `Update Subscription` with `diagnostic_sample=true` and choose `diagnostic_sample_size` (default 100). The diagnostic sample reports a bounded set of failure categories and preserves the published subscription regardless of its healthy-node ratio; commit-message prefixes do not enable diagnostic sampling. The GitHub-hosted job still has a six-hour limit, so a scan that reaches its configured run budget is reported as incomplete and preserves the previous subscription.

The workflow pins Xray to `v26.12.22` and sing-box to `v1.14.12`; update either pin only after validating the generated configs against that release. VLESS (including `nm-vless`), VMess, Trojan, and Shadowsocks use Xray. Hysteria2 (including `hy2://`), Hysteria v1, TUIC, AnyTLS, SOCKS4/4a/5, NaiveProxy (`naive+https://`), complete WireGuard/WARP links, and SSR `origin`/`plain` links use sing-box. Other SSR modes and GitHub-discovered schemes without a compatible adapter are listed in the run logs and are not published as working nodes.

## Files

- `urls.txt` → input subscription sources
- `github-discovered-sources.txt` → candidate file URLs found by the latest GitHub discovery run
- `github-discovered-configs.txt` → up to 5,000 parsed config links collected from discovered files (not necessarily healthy)
- `source-failures.csv` → latest retry state with readable source URLs, failure reasons, and retry times
- `failed-sources.json` → source failure classification and retry schedule (source URLs are represented by hashes)
- `my-sub.txt` → final Base64 subscription
- `valid-servers.txt` → same Base64 data as `my-sub.txt`; kept as a compatibility URL
- `.telegram-message-ids.json` → config fingerprints, Telegram message IDs, and API error details for messages the Bot API permanently refused to delete

The discovery and failure reports are committed to this repository so they can be inspected directly on GitHub. `github-discovered-configs.txt` contains raw public VPN links and may include credential-like values; anyone with repository access can read them.

The Telegram bot must be an administrator with permission to post and delete messages. Telegram only allows bots to delete messages within its supported deletion window. If the Bot API permanently refuses a delete request with HTTP 400, the message ID is retained in `.telegram-message-ids.json` as undeletable and synchronization continues; permission errors and other API failures still stop synchronization. On the first run after upgrading from the previous publication format, saved message IDs are used to remove the old summary, names-only list, and file posts before the refreshed summary/files and per-config posts are published. Messages created before tracking was enabled cannot be removed automatically. The previous run's summary and subscription files are replaced only after the configured source-coverage threshold and healthy-node quality check pass.

`my-sub.txt` and `valid-servers.txt` intentionally contain the same Base64-encoded subscription so either endpoint works in subscription clients. The Telegram summary keeps both raw subscription URLs together in a copyable code block and shows a compact list of sample configs, matching the earlier post format.

New config posts are grouped into Telegram messages below the API message-size limit to reduce per-message rate-limit delays. The state file maps each config fingerprint to its containing message, allowing the updater to retain or edit a batch when only some of its configs remain healthy.

The displayed `Xray RTT` is the elapsed time for an HTTPS probe through the tested Xray configuration. It is not a guarantee of general VPN performance or availability for other destinations. Health checks include previously published nodes and newly discovered nodes first, then fill remaining capacity by config hash. A small number of transient source failures are recorded and retried; publishing still requires the configured source-coverage threshold and the existing healthy-node quality gate. Permanently unavailable feeds and feeds that contain no supported configs are commented out in `urls.txt` with their failure IDs for auditability.

## Notes

The project is designed for automated GitHub-hosted updates and periodic validation of live VPN servers.

## Pipeline V2 foundation

The repository also contains an opt-in, resumable Pipeline V2 implementation. The existing
`dotnet run` behavior remains unchanged; the distributed commands are separate:

```bash
dotnet run --configuration Release -- collect
dotnet run --configuration Release -- validate --worker-id worker-01
dotnet run --configuration Release -- aggregate
dotnet run --configuration Release -- publish
dotnet run --configuration Release -- maintenance
```

Pipeline V2 provides:

- canonical SHA-256 configuration fingerprints;
- deterministic SHA-256 partitioning across configurable logical workers;
- atomic local `pipeline-checkpoint.json` and `pipeline-queue.json` persistence;
- gzip-compressed checkpoint shards for Git persistence, each kept below GitHub's 100 MB per-file limit;
- processing leases that are recovered by `maintenance`;
- isolated `worker-results/worker-NN.json` artifacts;
- aggregation that rejects run mismatches and missing worker artifacts unless an explicit diagnostic override is set;
- a 100-worker default GitHub Actions matrix in `.github/workflows/Validate.yaml`.

The default worker count is 100 (`worker-01` through `worker-100`). Change it with
`VPN_WORKER_COUNT` or the workflow's `worker_count` dispatch input; worker IDs are generated
sequentially as `worker-01`, `worker-02`, and so on. For bounded verification runs, set
the `validation_limit` workflow input; configurations are selected by sorted fingerprint,
so the sample is repeatable.
GitHub Actions capacity is not assumed: configure concurrency and runner availability,
and do not treat the workflow as a 24/7 server. GitHub-hosted jobs are event-driven and
scheduled infrastructure with finite execution limits.

The checkpoint stores validation status, latency, test timestamp, validation version,
failure count, worker lease, and configuration fingerprints. Healthy records retain their
links for publishing; links are omitted from non-healthy records to reduce durable state size.
The queue is transferred as a GitHub Artifact and is not committed to Git. Compressed
checkpoint chunks are committed instead; `PipelineCheckpointStore` reassembles them when
loading. Intermediate artifacts expire after seven days.

To run Pipeline V2, trigger **Validate Pipeline V2** manually or push the
`feature/pipeline-v2-foundation` branch. The workflow uses the existing Xray and sing-box
pins and creates one immutable queue artifact before starting the configured logical validation jobs.
The aggregation job verifies all worker result structures and run identifiers before writing
the checkpoint. Set `PIPELINE_ALLOW_INCOMPLETE=true` only for diagnostics; normal aggregation
fails safely when a worker artifact is missing.

To resume only the persistence step from an already completed aggregation, manually run
**Validate Pipeline V2** on the same feature branch and set `resume_run_id` to the failed
run ID and `resume_attempt` to the attempt containing its checkpoint artifact. This mode
downloads the saved checkpoint and does not re-run collection or validation workers.

The `publish` command uses the existing Telegram configuration and idempotent message-state
file. It publishes only healthy records. Existing Telegram secrets remain:

- `TELEGRAM_BOT_TOKEN`
- `TELEGRAM_CHAT_ID`

No bot credentials belong in source files or workflow YAML.

## Optional Android probe-report API

The updater workflow is a scheduled job and does not keep an HTTP server running. To accept
opt-in Android reports, host this project as a separate long-running .NET 10 service with a
persistent writable data directory, then start it with:

```bash
dotnet run --configuration Release -- --serve-api
```

Set `ASPNETCORE_URLS` to the host's internal listen address and terminate TLS at a trusted
reverse proxy. The service provides:

- `POST /api/reports` — accepts batches of up to 50 reports containing a random report ID,
  a SHA-256 server fingerprint, network type, success, latency, and observation time.
  Reports older than seven days are rejected. It does not accept VPN links, account
  identifiers, or a client-supplied IP address.
- `GET /api/reports?network=wifi|mobile|other` — returns seven-day aggregates only after at
  least five samples, including success rate and approximate median latency.
- `GET /health` — health check.

Aggregates are persisted to `data/probe-reports.json`; mount that directory on durable
storage and keep it out of source control. The report ID makes client retries idempotent.
Uploads are rate-limited per apparent source IP, and batches are limited to 64 KB. Run one
API instance unless the JSON store is replaced with shared transactional storage.

### Anonymous app telemetry

The same API accepts `POST /api/telemetry` batches containing a random event ID, event kind
(`install` or `error`), app version, Android API level, and an error class name when applicable.
It rejects raw exception messages, stack traces, VPN configs, and device identifiers. A reinstall
or cleared app data can be counted as another installation; this is an installation-event count,
not a unique physical-device count. The API uses the request IP only for rate limiting and does
not persist or forward it.

Telemetry is on by default in Android Settings, is disclosed there, and can be disabled. The API
keeps aggregate counters and random event IDs for retry deduplication for 30 days in
`data/anonymous-telemetry.json`. GitHub receives only the aggregate counters in one open issue
titled `MATIN VPN anonymous telemetry`; per-event IDs and event payloads are not published.
If the repository is public, these aggregate totals are public too.

Configure these values only in the long-running API host:

- `MATIN_GITHUB_TOKEN` — a GitHub token with Issues read/write permission for the destination
  repository. Store it as a host secret; never add it to Android, source control, or app settings.
- `MATIN_GITHUB_REPOSITORY` — optional `owner/repository`; defaults to `matin-poyani/MATIN-VPN`.

The API creates the dashboard issue on its first successful publication and updates its body with
aggregate totals. If GitHub is not configured or unavailable, the API returns `503` so Android
keeps the queued events and retries later. Build the Android app with
`vpnReportApiUrl` or `VPN_REPORT_API_URL` set to the API's public HTTPS origin; without it,
telemetry remains queued locally and cannot reach GitHub. The API host necessarily sees the
client connection IP, but the GitHub issue does not receive it.

The `/api/reports` upload is public and its rankings are untrusted community signals, not
authenticated measurements. Rate limiting reduces simple abuse but cannot prove a client actually
tested a server; do not use these rankings alone for security decisions or unattended VPN
connections. Strong authenticity would require platform attestation or another trusted client
identity mechanism.

Android server-probe report upload (`/api/reports`) is disabled until the user opts in and
`vpnReportApiUrl` (or `VPN_REPORT_API_URL`) is configured at Android build time. The current report groups are
Wi-Fi/mobile/other, not ISP/ASN-specific. Exact ASN grouping requires a privacy-reviewed
IP-to-ASN database at the API host; this implementation deliberately does not forward
client IP addresses to a third-party lookup service. The API must be deployed separately
before the Android reporting switch can upload or retrieve crowd rankings. With consent
and a configured API URL, Android stores reports locally and schedules up to four additional
Xray checks every six hours while connected to a network.

## Required Telegram channel membership

The same API can verify membership in `@vpn_free_iranin` before the Android app displays
servers or allows a VPN connection. The bot must be an administrator of the channel. Configure
these values only on the API host:

- `TELEGRAM_BOT_TOKEN` — the bot token; never put it in Android `BuildConfig` or source control.
- `PUBLIC_API_BASE_URL` — the API's public HTTPS origin, for example `https://api.example.com`.

Register that HTTPS domain for the bot's Telegram Login Widget in BotFather. Build the Android
app with `VPN_REPORT_API_URL` set to the same API origin. The app opens Telegram's hosted login
widget, the API validates its signed response, and then checks `getChatMember` server-side.
Membership challenges expire after five minutes. If the API URL, bot token, or public origin is
not configured, membership verification fails closed and the app keeps servers locked.

Server-probe report upload remains an explicit opt-in; membership verification does not enable it.
The anonymous telemetry endpoint described above is separate and controlled by its own Settings switch.
