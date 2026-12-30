# WeaveNode — VPN Subscription Updater

WeaveNode downloads VPN subscription URLs from `urls.txt`, parses valid configurations, validates the servers, and publishes healthy results through compatible subscription URLs.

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
  - `subscriptions/all-configs.txt` → plain-text master subscription containing all eligible configurations
  - `subscriptions/protocols/*.txt` → protocol-specific plain-text subscriptions
  - `my-sub.txt` → Base64 final subscription
  - `valid-servers.txt` → identical Base64 subscription content for compatibility with existing links
  - `serversvalid.txt` → identical Base64 subscription content for the legacy output name

## Requirements

- .NET 10 SDK
- Xray and sing-box binaries installed (required to validate their supported protocols)

## Run locally

```bash
dotnet run
dotnet test .\tests\WeaveNode.Tests.csproj
```

## GitHub Actions

The production workflow in `.github/workflows/Validate.yaml`:

- runs Pipeline V2 on pushes to `main`, every five minutes, and on manual dispatch
- collects all unique configurations from configured feeds and bounded GitHub discovery, then validates them through a 10-worker matrix by default (no configuration-count cap)
- installs Xray and sing-box so VLESS, VMess, Trojan, Shadowsocks, Hysteria2, and TUIC are validated by their protocol runtimes
- commits subscription outputs when at least 95% of configured sources succeed and output-quality checks pass; failed-source retry state can be committed separately
- searches GitHub on each run; repository search works without a token, while code search requires the optional `GH_SEARCH_TOKEN` Actions secret
- runs every five minutes, after commits to `main`, or on demand through `workflow_dispatch`
- persists failed-source retry state in `failed-sources.json`; incomplete runs retain the last valid subscription files
- writes the latest GitHub candidates to `github-discovered-sources.txt`, up to 5,000 parsed configs to `github-discovered-configs.txt`, and source failures with their URLs to `source-failures.csv`; Actions commits these reports even when the healthy-node gate rejects publication
- comments configured sources out of `urls.txt` after at least four permanent/invalid-content failures; transient timeouts and network errors are not automatically disabled

### Telegram setup

Automatic Telegram publishing needs this repository Actions secret:

- `TELEGRAM_BOT_TOKEN` → bot token from BotFather

Add it under **GitHub repository → Settings → Secrets and variables → Actions → New repository secret**. Do not put the bot token in source files, `appsettings.json`, workflow YAML, or commit history; a private repository is not a substitute for a secret store.

The production workflow sends all Telegram publication content—configuration batches, the summary, and subscription documents—to the linked group `@vpnfreeiranin`, not to the channel. The default target comes from the group's public URL, `https://t.me/vpnfreeiranin`. To override it, set the repository Actions variable `TELEGRAM_GROUP_CHAT_ID` to a group username such as `@mygroup` or its numeric chat ID. The bot must be a member of that group and have permission to send messages and delete its prior posts. The old `TELEGRAM_CHAT_ID` secret is not used by the production workflow.

Each scheduled or manually dispatched workflow run validates the nodes and synchronizes the group: only newly healthy configs are posted in compact name-and-link batches, configs already in the group are not reposted, and configs that fail validation in a later run are removed from their message or deleted when no configs remain in it. The previous run's summary and subscription files are replaced only after at least 95% of configured sources succeed and the healthy-node quality check passes; incomplete or unexpectedly degraded runs preserve the previous output and group messages.

To enable GitHub code search, add `GH_SEARCH_TOKEN` as an Actions secret. A token is optional: without it, repository search still discovers candidate repositories, but code search is skipped. Use a read-only token, keep it in Actions secrets, and never commit it. Discovery is bounded to recent search results, at most 15 repositories and 100 candidate files per run; discovered sources are best-effort and do not weaken the coverage gate for the manually configured sources.

The pipeline settings can be changed under **Settings → Secrets and variables → Actions → Variables**:

- `VPN_HEALTH_CONCURRENCY` → parallel health checks (default `32`, maximum `64`).
- `VPN_PROXY_TIMEOUT_SECONDS` → proxy probe timeout (default `15`, maximum `120`).

All collected configurations are partitioned over 10 logical workers by default. The workflow matrix allows up to 10 concurrent jobs, and each validation job has a six-hour timeout; actual concurrency depends on runner availability. Incomplete worker results fail aggregation and preserve the prior subscription outputs.

All health checks run through the protocol client directly; TCP is not used as a precheck or pass/fail gate. Production runs do not apply a configuration-count limit.

The workflow pins Xray to `v26.12.22` and sing-box to `v1.14.12`; update either pin only after validating the generated configs against that release. VLESS (including `nm-vless`), VMess, Trojan, and Shadowsocks use Xray. Hysteria2 (including `hy2://`), Hysteria v1, TUIC, AnyTLS, SOCKS4/4a/5, NaiveProxy (`naive+https://`), complete WireGuard/WARP links, and SSR `origin`/`plain` links use sing-box. Other SSR modes and GitHub-discovered schemes without a compatible adapter are listed in the run logs and are not published as working nodes.

## Files

- `urls.txt` → input subscription sources
- `github-discovered-sources.txt` → candidate file URLs found by the latest GitHub discovery run
- `github-discovered-configs.txt` → up to 5,000 parsed config links collected from discovered files (not necessarily healthy)
- `source-failures.csv` → latest retry state with readable source URLs, failure reasons, and retry times
- `failed-sources.json` → source failure classification and retry schedule (source URLs are represented by hashes)
- `my-sub.txt` → final Base64 subscription
- `valid-servers.txt` and `serversvalid.txt` → same Base64 data as `my-sub.txt`; kept as compatibility URLs
- `.telegram-message-ids.json` → config fingerprints, Telegram message IDs, and API error details for messages the Bot API permanently refused to delete

The discovery and failure reports are committed to this repository so they can be inspected directly on GitHub. `github-discovered-configs.txt` contains raw public VPN links and may include credential-like values; anyone with repository access can read them.

The Telegram bot must be an administrator with permission to post and delete messages. Telegram only allows bots to delete messages within its supported deletion window. If the Bot API permanently refuses a delete request with HTTP 400, the message ID is retained in `.telegram-message-ids.json` as undeletable and synchronization continues; permission errors and other API failures still stop synchronization. On the first run after upgrading from the previous publication format, saved message IDs are used to remove the old summary, names-only list, and file posts before the refreshed summary/files and per-config posts are published. Messages created before tracking was enabled cannot be removed automatically. The previous run's summary and subscription files are replaced only after the configured source-coverage threshold and healthy-node quality check pass.

`my-sub.txt`, `valid-servers.txt`, and `serversvalid.txt` intentionally contain the same Base64-encoded subscription so existing subscription URLs remain compatible. The Telegram summary keeps the subscription URLs together in a copyable code block and shows a compact list of sample configs.

New config posts are grouped into Telegram messages below the API message-size limit to reduce per-message rate-limit delays. The state file maps each config fingerprint to its containing message, allowing the updater to retain or edit a batch when only some of its configs remain healthy.

The displayed `Xray RTT` is the elapsed time for an HTTPS probe through the tested Xray configuration. It is not a guarantee of general VPN performance or availability for other destinations. Every unique collected configuration is health-checked in stable fingerprint order. A small number of transient source failures are recorded and retried; publishing still requires the configured source-coverage threshold and the existing healthy-node quality gate. Permanently unavailable feeds and feeds that contain no supported configs are commented out in `urls.txt` with their failure IDs for auditability.

## Notes

The project is designed for automated GitHub-hosted updates and periodic validation of live VPN servers.

## Pipeline V2 production architecture

Pipeline V2 is the only production update workflow. Running `dotnet run` locally also uses
Pipeline V2; the distributed commands are available for orchestrated runs:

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
- immediate per-result worker checkpoints in `pipeline-checkpoints/<run>/<worker>/records/<sha256>.json`, written through a flushed temporary file and atomic rename before validation work is counted as complete;
- per-worker manifests listing the immutable expected fingerprints; a worker is complete only when its durable records exactly match that list;
- optional in-flight Git commits and pushes to isolated `pipeline-checkpoint-<run>-<worker>` branches, with bounded retry/rebase and no force-push;
- aggregation recovery from worker checkpoint branches if a worker artifact is missing, corrupt, or incomplete;
- transactional replacement and startup recovery for all three identical subscription outputs;
- gzip-compressed checkpoint shards for Git persistence, each kept below GitHub's 100 MB per-file limit;
- processing leases that are recovered by `maintenance`;
- isolated `worker-results/worker-NN.json` artifacts;
- aggregation that rejects run mismatches, invalid worker artifacts, and missing worker results;
- guarded output generation that preserves the last valid subscription when source coverage or healthy-node quality gates fail;
- a configurable production GitHub Actions matrix in `.github/workflows/Validate.yaml`.

Worker count defaults to `auto`: the queue creates no more workers than configurations
and caps the count at `VPN_MAX_PARALLEL_WORKERS` (default `20`). The validation matrix
runs at the same configured cap, avoiding workers beyond the requested matrix
parallelism. GitHub may still queue jobs when the account's available concurrency is
lower than this cap. For manual dispatch, `worker_count=0` selects automatic mode; a positive
value overrides the count up to the configured parallel cap. Set the repository Actions
variable `VPN_MAX_PARALLEL_WORKERS` to tune both the auto cap and matrix parallelism
(valid range `1`–`256`). This is a requested concurrency limit: GitHub plan and runner
availability may still lower actual simultaneous jobs. GitHub Actions is event-driven,
not a 24/7 server, and a higher cap can increase runner consumption/cost.

Worker checkpoints are keyed by the configuration's stable SHA-256 fingerprint, not by a
queue index. Each record stores protocol, validation result, first-seen and last-tested times,
worker ID, retry state, and persistence status. The immutable queue and worker artifacts are
also transferred as GitHub Artifacts; artifacts expire after seven days. Worker branches are
the primary recovery path while validation is running. After aggregation, compressed
checkpoint chunks are committed to `main`; `PipelineCheckpointStore` reassembles them for
output recovery.

The workflow reserves a configurable execution budget below the six-hour validation job
timeout. Relevant repository Actions variables are:

- `VPN_RUN_BUDGET_MINUTES` → worker execution budget (default `330`, maximum `350`); collection and aggregation use smaller fixed budgets.
- `VPN_MAX_PARALLEL_WORKERS` → automatic worker cap and validation matrix parallelism (default `20`, range `1`–`256`). Automatic worker count is `min(configuration count, cap)`. The host's GitHub Actions concurrency allowance may be lower.
- `VPN_CHECKPOINT_MAX_CONFIGS_BETWEEN_PUSHES` → validated configurations between Git pushes (default `1`, maximum `500`). Each result is first flushed locally; the default then pushes it before moving on, minimizing the runner-loss window. Raising this value reduces commits but means results since the last successful push are not recoverable if the runner itself is lost.
- `VPN_HEALTH_CONCURRENCY` → health checks per worker (default derived from `VPN_MAX_PARALLEL_WORKERS` to keep aggregate default concurrency at or below about `320` probes, maximum `64`).
- `VPN_PROXY_TIMEOUT_SECONDS` → proxy probe timeout (default `15`, maximum `120`).

On a GitHub job retry, the previous attempt's immutable queue is restored and uploaded for
the new attempt; already-persisted healthy fingerprints are skipped, and unfinished or failed
items are retried. To resume an interrupted validation in a new manual run, set
`resume_validation_run_id` and `resume_validation_attempt` to the run and attempt that own
the queue artifact. The worker branches are reused. To restore outputs after aggregation
completed but its final commit failed, use `resume_run_id` and `resume_attempt` instead.

The application flushes each validated record before continuing and pushes worker checkpoints
while the job is active; the final aggregation/cleanup step is not the primary persistence
mechanism. Artifacts and final checkpoint commits provide additional recovery paths. GitHub
cannot guarantee recovery from a hard runner loss of data that has not yet been pushed; with
the default push interval of one, at most the currently in-flight validation lacks a remote
checkpoint. Checkpoint pushes use repository contents write permission and isolated per-worker
branches, then remove those branches only after the aggregate state is committed.

The production workflow creates an immutable queue before validation. Configured sources
are retried and recorded; collection requires at least 95% configured-source coverage.
Missing or invalid worker results prevent aggregation, and output publication requires a
non-empty healthy set that has not dropped below the configured healthy-node ratio.

### Scaling characteristics and current boundaries

Worker checkpoint writes and resume lookups use the fingerprint-derived record path
directly; saving one result no longer reloads every earlier result for that worker.
Validation also avoids keeping a second in-memory dictionary of all prior worker results.
When a worker is marked complete, its expected records are checked one at a time against
the durable files. Android catalog files are written line-by-line, and fast-start/chunk
sizes are positive configurable values rather than hard-coded catalog ceilings.

These changes reduce repeated checkpoint I/O and avoid buffering rendered subscription
files as one large string. They do **not** yet make the entire application memory-bounded:
source collection still retains the deduplicated queue in memory, `pipeline-queue.json`
and the authoritative `configurations.json` catalog are whole-document JSON, worker
artifacts and final aggregation materialize records, and Android ranking currently
materializes eligible candidates and manifest IDs. Consequently, the current code has
no explicit total-configuration rejection threshold, but millions-scale throughput and
memory use have not been established. A persistent indexed queue/catalog and streaming
collection, aggregation, and Android ranking remain necessary before claiming that
datasets larger than available RAM are supported.

For an end-to-end orchestration check without connecting to VPN endpoints, trigger
**Validate Pipeline V2 (Mock)**. It uses synthetic configurations and mock health checks,
then pushes its checkpoint to a per-run `pipeline-mock-validation-*` branch. This verifies
workflow orchestration, not live VPN availability.

To resume only checkpoint persistence after aggregation completed but its final commit failed,
manually run **Update Subscription (Pipeline V2)** on `main` and set `resume_run_id` to that
run ID and `resume_attempt` to the attempt containing its checkpoint artifact. This mode
downloads the saved checkpoint and does not re-run collection or validation workers.

The `publish` command uses the Telegram target configuration and idempotent message-state
file. It publishes only healthy records. Existing Telegram settings are:

- `TELEGRAM_BOT_TOKEN`
- `TELEGRAM_GROUP_CHAT_ID` for the group target (optional outside Actions)
- `TELEGRAM_CHAT_ID` as a legacy/local target fallback

No bot credentials belong in source files or workflow YAML.

## Unified subscription storage

The storage catalog is authoritative; text subscriptions are projections that can be
rebuilt from it. A worker flushes each validation record to its SHA-256-keyed checkpoint
before counting that configuration as complete. The aggregation stage then synchronizes
the accepted cycle into the catalog and subscription files. If an output write is
interrupted, the pending storage transaction is recovered on the next run and the
projections are regenerated from the catalog.

| Path | Content and purpose |
| --- | --- |
| `subscriptions/all-configs.txt` | UTF-8 plain-text master containing every eligible configuration, including entries beyond a per-protocol file limit. |
| `subscriptions/protocols/<protocol>.txt` | UTF-8 plain-text output for one supported protocol; the default limit is 1,000 entries per protocol. |
| `subscriptions/metadata/configurations.json` | Authoritative records, including normalized protocol, SHA-256 fingerprint, health, latency, first-seen and last-validation timestamps, worker, retry state, and persistence state. |
| `subscriptions/metadata/checkpoints.json` | Pending/completed transaction state and hashes of the expected output files. |
| `subscriptions/metadata/protocol-statistics.json` | Counts for eligible, written, rejected, and capacity-limited configurations by protocol. |

The legacy URLs `my-sub.txt`, `valid-servers.txt`, and `serversvalid.txt` remain
Base64-encoded aliases of the master subscription. The files are replaced as part of
the same recoverable projection transaction; their format and existing URLs are kept
for consumers. The first storage run imports existing subscription data from all three
legacy files and deduplicates it by normalized configuration fingerprint. Imported
entries retain their prior published/healthy classification for compatibility, but
their original validation latency is unknown and is not reconstructed.

The protocol outputs are `anytls.txt`, `hysteria.txt`, `hysteria2.txt`,
`naive-https.txt`, `shadowsocks.txt`, `socks4.txt`, `socks4a.txt`, `socks5.txt`,
`ssr.txt`, `trojan.txt`, `tuic.txt`, `vless.txt`, `vmess.txt`, `warp.txt`, and
`wireguard.txt`. Scheme aliases such as `nm-vless`, `hy2`, `ss`, and `socks` are
written to their canonical protocol file. The master includes all eligible records
even when a protocol-specific file reaches its limit. Within each protocol file,
healthy status, lower latency, recent validation, and then fingerprint determine
which entries are retained.

Storage defaults can be overridden in `appsettings.json` or through .NET environment
configuration keys (use double underscores for nested keys):

```json
{
  "storage": {
    "masterFile": "subscriptions/all-configs.txt",
    "protocolDirectory": "subscriptions/protocols",
    "metadataDirectory": "subscriptions/metadata",
    "onlyStoreHealthyConfigurations": true,
    "removeDuplicates": true,
    "maximumConfigurationsPerProtocol": {
      "anytls": 1000,
      "hysteria": 1000,
      "hysteria2": 1000,
      "naive-https": 1000,
      "shadowsocks": 1000,
      "socks4": 1000,
      "socks4a": 1000,
      "socks5": 1000,
      "ssr": 1000,
      "trojan": 1000,
      "tuic": 1000,
      "vless": 1000,
      "vmess": 1000,
      "warp": 1000,
      "wireguard": 1000
    }
  }
}
```

For example, `storage__maximumConfigurationsPerProtocol__vless=1500` changes the
VLESS file limit. Limits accept values from 0 through 1,000,000; duplicate removal
is mandatory, so disabling it is rejected. Configure output paths together so the
master, protocol files, and metadata remain on persistent storage.

## MATIN VPN Android catalog

After a complete worker aggregation passes the existing source-coverage and healthy-node
gates, Pipeline V2 publishes an additional catalog under `subscriptions/android/`.
It does not replace or change the format of `my-sub.txt`, `serversvalid.txt`,
`valid-servers.txt`, the master subscription, or protocol subscription files.

| Path | Content |
| --- | --- |
| `subscriptions/android/manifest.json` | Versioned manifest, actual counts, engine mapping, checksums, protocol counts, and stable IDs aligned with each file's lines. |
| `subscriptions/android/fast-start.txt` | Up to 300 prioritized raw links; this is a bootstrap subset, not the complete catalog. |
| `subscriptions/android/chunks/chunk-NNNN.txt` | The complete catalog, in stable fingerprint order, with each eligible configuration appearing in exactly one chunk. |

The default chunk size is 150. Chunks use the configured size, except for the final
chunk, which may be smaller. The number of chunks grows dynamically with the catalog;
there is no configured catalog-count ceiling. No per-protocol storage-file
limit is applied to this catalog.

The initial manifest contract uses `schemaVersion: 1` and the exact `supportedProtocols`
and `engineRequirements` lists below. `configurationIds` on `fastStart` and each chunk
are backward-compatible optional fields: each ID is the lowercase SHA-256 configuration
fingerprint for the link at the same zero-based line position. `protocolCounts` reports
the actual count for each supported protocol, including zero when no eligible result
exists for that protocol in the catalog.

```json
{
  "schemaVersion": 1,
  "catalogVersion": "content-version",
  "generatedAt": "ISO-8601 timestamp",
  "totalConfigurations": 0,
  "supportedProtocols": [
    "vless", "vmess", "trojan", "shadowsocks", "hysteria2", "tuic"
  ],
  "engineRequirements": {
    "xray": ["vless", "vmess", "trojan", "shadowsocks"],
    "sing-box": ["hysteria2", "tuic"]
  },
  "fastStart": {
    "path": "fast-start.txt",
    "count": 0,
    "sha256": "",
    "configurationIds": []
  },
  "chunks": [
    {
      "id": "chunk-0001",
      "path": "chunks/chunk-0001.txt",
      "count": 0,
      "sha256": "",
      "configurationIds": []
    }
  ],
  "protocolCounts": {
    "vless": 0,
    "vmess": 0,
    "trojan": 0,
    "shadowsocks": 0,
    "hysteria2": 0,
    "tuic": 0
  }
}
```

Every text file contains one raw configuration URI per line. A client should fetch the
manifest first, verify each downloaded file's SHA-256 over its exact UTF-8 bytes, and
associate line `i` with `configurationIds[i]`. The ID is the backend's existing stable
configuration fingerprint; chunk IDs and line order are deterministic for the same
catalog. `catalogVersion` is a SHA-256 content version derived from the file paths and
checksums, so it does not change when only `generatedAt` changes.

The fast-start ranking considers only successfully runtime-validated, durably stored
configurations. It uses the backend's measured VPN RTT, up to five persisted validation
samples, failures in the last seven days, supported engine mapping, last successful
validation time, and the fingerprint as a deterministic tie-breaker. It seeds the
fast-start set with the best available entry for each supported protocol before filling
the remaining slots by rank. Legacy-imported links are not treated as validated; they
become eligible only after a real backend validation. Client-side network checks remain
necessary because backend measurements are only an initial priority signal.
Automated catalog-size tests use synthetic configurations and verify generation only;
they are not live connectivity tests.

Publication writes and verifies all staged files, including counts, protocol coverage,
IDs, and checksums, then writes the manifest last. The complete directory is swapped
with a recoverable backup; an interrupted swap restores the prior valid catalog on the
next run. The aggregator invokes this only after all worker partitions have been
verified. Existing subscription files remain the compatibility surface if the Android
catalog cannot be generated.

The production download URLs are:

- `https://raw.githubusercontent.com/matin-poyani/VPNBACKEND/main/subscriptions/android/manifest.json`
- `https://raw.githubusercontent.com/matin-poyani/VPNBACKEND/main/subscriptions/android/fast-start.txt`
- Chunk paths are relative to the manifest directory, for example
  `https://raw.githubusercontent.com/matin-poyani/VPNBACKEND/main/subscriptions/android/chunks/chunk-0001.txt`.

MATIN VPN integration should treat `fast-start.txt` as an early subset and continue
fetching chunks for the complete catalog; the same configuration intentionally appears
in fast-start and in exactly one chunk. Select Xray for VLESS/VMess/Trojan/Shadowsocks
and sing-box for Hysteria2/TUIC, verify checksums before importing, and test connectivity
from the user's network independently. `VPN_ANDROID_CATALOG_FAST_START_COUNT` changes
the fast-start maximum (default `300`, must be positive); `VPN_ANDROID_CATALOG_CHUNK_SIZE`
changes the chunk size (default `150`, must be positive). Both settings are resource
trade-offs rather than limits on the total catalog size. The output directory
can be changed with `androidCatalog:outputDirectory` in `appsettings.json`.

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
