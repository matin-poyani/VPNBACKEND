# VPN Subscription Updater

This project downloads VPN subscription URLs from `urls.txt`, parses valid configs, validates the servers, and writes the final healthy results to `my-sub.txt`.

## What it does

- Reads all subscription URLs from `urls.txt`
- Downloads and parses subscription content
- Extracts VMess, VLESS, and Trojan configs
- Validates each server using TCP and Xray
- Measures Xray RTT through a local SOCKS proxy and labels it explicitly
- Removes duplicate and invalid entries
- Sends each healthy config to Telegram once, keeps it published while it remains healthy, and deletes its message after it fails a later health check
- Publishes each config as one message containing its name and link, alongside the summary and subscription files; it does not post a separate names-only server list
- Writes:
  - `my-sub.txt` → Base64 final subscription
  - `valid-servers.txt` → readable plain-text list of healthy links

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
- runs the updater
- writes the output files
- commits and pushes only when the result actually changes
- runs every five minutes; `workflow_dispatch` runs it on demand

### Telegram setup

Automatic publishing is enabled when these repository Actions secrets are configured:

- `TELEGRAM_BOT_TOKEN` → bot token from BotFather
- `TELEGRAM_CHAT_ID` → public channel username such as `@vpn_free_iranin`, or the numeric chat ID for a private channel

Add them under **GitHub repository → Settings → Secrets and variables → Actions → New repository secret**. Do not put the bot token in source files, `appsettings.json`, workflow YAML, or commit history; a private repository is not a substitute for a secret store. Add the bot to the channel as an administrator with permission to post and delete messages. Each scheduled or manually dispatched workflow run validates the nodes and synchronizes the channel: only newly healthy configs are posted as individual name-and-link messages, configs already in the channel are not reposted, and configs that fail validation in a later run are deleted. The previous run's summary and subscription files are replaced, and no separate names-only server list is posted. If subscriptions were fetched and tested but none pass validation, the channel's tracked config messages are deleted. If no configs can be fetched at all, the run preserves the existing output and channel messages.

## Files

- `urls.txt` → input subscription sources
- `my-sub.txt` → final Base64 subscription
- `valid-servers.txt` → readable healthy server list
- `.telegram-message-ids.json` → config fingerprints and Telegram message IDs used to avoid reposts and delete configs that later fail validation

The Telegram bot must be an administrator with permission to post and delete messages. Telegram only allows bots to delete messages within its supported deletion window; if a tracked message can no longer be deleted, synchronization stops rather than silently losing track of channel state. On the first run after upgrading from the previous publication format, saved message IDs are used to remove the old summary, names-only list, and file posts before the refreshed summary/files and per-config posts are published. Messages created before tracking was enabled cannot be removed automatically.

The displayed `Xray RTT` is the elapsed time for an HTTPS probe through the tested Xray configuration. It is not a guarantee of general VPN performance or availability for other destinations.

## Notes

The project is designed for automated GitHub-hosted updates and periodic validation of live VPN servers.
