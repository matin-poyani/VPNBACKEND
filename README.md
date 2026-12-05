# VPN Subscription Updater

This project downloads VPN subscription URLs from `urls.txt`, parses valid configs, validates the servers, and writes the final healthy results to `my-sub.txt`.

## What it does

- Reads all subscription URLs from `urls.txt`
- Downloads and parses subscription content
- Extracts Shadowsocks, VMess, VLESS, and Trojan configs
- Validates each server using TCP and Xray
- Measures Xray RTT through a local SOCKS proxy and labels it explicitly
- Removes duplicate and invalid entries
- Sends healthy configs to Telegram in length-bounded batches, keeps each config tracked while it remains healthy, and removes or edits its containing message after a later health check
- Publishes config names and links in length-bounded messages, alongside the summary and subscription files; it does not post a separate names-only server list
- Writes:
  - `my-sub.txt` → Base64 final subscription
  - `valid-servers.txt` → identical Base64 subscription content for compatibility with existing links

## Requirements

- .NET 10 SDK
- Xray binary installed (required to validate servers and measure Xray RTT)

## Run locally

```bash
dotnet run
```

## GitHub Actions

The workflow in `.github/workflows/Update.yaml`:

- installs Xray
- runs the updater with bounded source and health-check concurrency, health-checks up to 20,000 deterministically selected nodes (including previously published nodes), and uses a 40-minute internal budget
- commits subscription outputs when at least 95% of configured sources succeed and output-quality checks pass; failed-source retry state can be committed separately
- runs every five minutes, after commits to `main`, or on demand through `workflow_dispatch`
- persists failed-source retry state in `failed-sources.json`; incomplete runs retain the last valid subscription files

### Telegram setup

Automatic publishing is enabled when these repository Actions secrets are configured:

- `TELEGRAM_BOT_TOKEN` → bot token from BotFather
- `TELEGRAM_CHAT_ID` → public channel username such as `@vpn_free_iranin`, or the numeric chat ID for a private channel

Add them under **GitHub repository → Settings → Secrets and variables → Actions → New repository secret**. Do not put the bot token in source files, `appsettings.json`, workflow YAML, or commit history; a private repository is not a substitute for a secret store. Add the bot to the channel as an administrator with permission to post and delete messages. Each scheduled or manually dispatched workflow run validates the nodes and synchronizes the channel: only newly healthy configs are posted in compact name-and-link batches, configs already in the channel are not reposted, and configs that fail validation in a later run are removed from their message or deleted when no configs remain in it. The previous run's summary and subscription files are replaced only after all configured sources are collected and the healthy-node quality check passes; incomplete or unexpectedly degraded runs preserve the previous output and channel messages.

## Files

- `urls.txt` → input subscription sources
- `failed-sources.json` → source failure classification and retry schedule (source URLs are represented by hashes)
- `my-sub.txt` → final Base64 subscription
- `valid-servers.txt` → same Base64 data as `my-sub.txt`; kept as a compatibility URL
- `.telegram-message-ids.json` → config fingerprints, Telegram message IDs, and API error details for messages the Bot API permanently refused to delete

The Telegram bot must be an administrator with permission to post and delete messages. Telegram only allows bots to delete messages within its supported deletion window. If the Bot API permanently refuses a delete request with HTTP 400, the message ID is retained in `.telegram-message-ids.json` as undeletable and synchronization continues; permission errors and other API failures still stop synchronization. On the first run after upgrading from the previous publication format, saved message IDs are used to remove the old summary, names-only list, and file posts before the refreshed summary/files and per-config posts are published. Messages created before tracking was enabled cannot be removed automatically. The previous run's summary and subscription files are replaced only after the configured source-coverage threshold and healthy-node quality check pass.

`my-sub.txt` and `valid-servers.txt` intentionally contain the same Base64-encoded subscription so either endpoint works in subscription clients. The Telegram post links to the requested GitHub file page for `valid-servers.txt` and also includes its raw URL for clients; use raw file URLs for client subscriptions, not GitHub HTML pages.

New config posts are grouped into Telegram messages below the API message-size limit to reduce per-message rate-limit delays. The state file maps each config fingerprint to its containing message, allowing the updater to retain or edit a batch when only some of its configs remain healthy.

The displayed `Xray RTT` is the elapsed time for an HTTPS probe through the tested Xray configuration. It is not a guarantee of general VPN performance or availability for other destinations. To keep runs within the Actions time budget, health checks are limited by `VPN_HEALTH_CHECK_MAX_NODES` (20,000 in Actions); selection is deterministic and includes nodes from the previous published list first, then fills the sample by config hash. A small number of transient source failures are recorded and retried; publishing still requires the configured source-coverage threshold and the existing healthy-node quality gate. Permanently unavailable feeds and feeds that contain no supported configs are commented out in `urls.txt` with their failure IDs for auditability.

## Notes

The project is designed for automated GitHub-hosted updates and periodic validation of live VPN servers.
