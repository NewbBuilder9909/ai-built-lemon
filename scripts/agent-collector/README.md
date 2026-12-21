# AssayerHQ local agent activity collector

Runs on your own machine on a daily schedule (or manually for historical backfill).
Vendor Admin API keys **never leave your machine** — they are read from your local OS secrets store and never appear in code, the repository, logs, command-line arguments, or the AssayerHQ server/database.

Uses Python 3.10+ standard library only (no `pip install` required).

## 1. Store your secrets in your OS secrets store

You need two secrets stored locally:
1. **Anthropic Admin API key** (from Claude Console → Settings → Admin API Keys, or a `read:analytics` key for Claude Enterprise).
   - Service: `assayerhq.anthropic.admin_key`
   - Account: `default`
2. **AssayerHQ write-only ingest token** (created on `/staffops/agent-activity/connectors`, scoped strictly to `agent_activity:write`).
   - Service: `assayerhq.ingest.token`
   - Account: `default`

### macOS Keychain
```bash
security add-generic-password -U -s assayerhq.anthropic.admin_key -a default -w
security add-generic-password -U -s assayerhq.ingest.token -a default -w
```
*(Leaving `-w` empty prompts interactively so the key is not saved in shell history.)*

### Linux Secret Service (`secret-tool`)
```bash
secret-tool store --label="Anthropic Admin API key" service assayerhq.anthropic.admin_key account default
secret-tool store --label="AssayerHQ ingest token" service assayerhq.ingest.token account default
```

### Windows Credential Manager
Store generic credentials under:
- Target: `assayerhq.anthropic.admin_key:default`
- Target: `assayerhq.ingest.token:default`

Or install Python's `keyring` package (`pip install keyring`) and run:
```powershell
python -m keyring set assayerhq.anthropic.admin_key default
python -m keyring set assayerhq.ingest.token default
```

## 2. Run manually

### Dry run (prints normalised rows to stdout; pushes nothing)
```bash
python3 scripts/agent-collector/run.py --vendor anthropic --days 3 --dry-run
```

### Daily collection and push
```bash
python3 scripts/agent-collector/run.py \
  --vendor anthropic \
  --days 2 \
  --ingest-url https://your-assayer-host/api/agent-activity/ingest
```
*(Collecting the last 2 UTC days covers yesterday's settled data plus today's partial data; AssayerHQ upserts on stable IDs so re-pushing the same dates never double-counts.)*

### Historical backfill
```bash
python3 scripts/agent-collector/run.py \
  --vendor anthropic \
  --from 2026-09-01 \
  --to 2026-12-20 \
  --ingest-url https://your-assayer-host/api/agent-activity/ingest
```
Ranges longer than 31 days are automatically split into contiguous 31-day UTC chunks to match Anthropic's Analytics API limit.

### Failure alerting
If a run fails, the collector exits with a non-zero status code and prints a clear, redacted error message to `stderr`. You can also pass:
- `--alert-webhook https://...` to POST a redacted JSON alert payload on failure.
- `--alert-command "notify-send 'AssayerHQ collector failed' \"$ASSAYER_ALERT_MESSAGE\""` to trigger a local desktop notification.

Secrets are scrubbed from all logs, exceptions, and alert payloads.

## 3. Daily scheduling examples (not installed automatically)

### Linux / macOS `cron` (runs daily at 06:15 local time)
```cron
15 6 * * * /usr/bin/python3 /path/to/ai-built-lemon/scripts/agent-collector/run.py --vendor anthropic --days 2 --ingest-url https://your-assayer-host/api/agent-activity/ingest >> "$HOME/.local/log/assayer-collector.log" 2>&1
```

### macOS `launchd` (`~/Library/LaunchAgents/com.assayerhq.agent-collector.plist`)
```xml
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>com.assayerhq.agent-collector</string>
  <key>ProgramArguments</key>
  <array>
    <string>/usr/bin/python3</string>
    <string>/path/to/ai-built-lemon/scripts/agent-collector/run.py</string>
    <string>--vendor</string><string>anthropic</string>
    <string>--days</string><string>2</string>
    <string>--ingest-url</string><string>https://your-assayer-host/api/agent-activity/ingest</string>
  </array>
  <key>StartCalendarInterval</key>
  <dict>
    <key>Hour</key><integer>6</integer>
    <key>Minute</key><integer>15</integer>
  </dict>
  <key>StandardOutPath</key><string>/tmp/assayer-collector.out.log</string>
  <key>StandardErrorPath</key><string>/tmp/assayer-collector.err.log</string>
</dict>
</plist>
```

### Windows Task Scheduler (PowerShell example)
```powershell
$action = New-ScheduledTaskAction -Execute "python.exe" -Argument "C:\path\to\ai-built-lemon\scripts\agent-collector\run.py --vendor anthropic --days 2 --ingest-url https://your-assayer-host/api/agent-activity/ingest"
$trigger = New-ScheduledTaskTrigger -Daily -At 06:15
Register-ScheduledTask -TaskName "AssayerHQ-AgentCollector" -Action $action -Trigger $trigger
```

## 4. Running the tests (fake data only)
```bash
python3 -m unittest discover -s scripts/agent-collector/tests -v
```

## 5. Adding another vendor adapter
Add a new subclass of `VendorAdapter` under `scripts/agent-collector/adapters/` and register it in `build_adapter()` in `collector.py`. Each adapter emits `NormalisedUsageRow` records with:
`date`, `vendor`, `workspace`, `model`, `input_tokens`, `output_tokens`, `cached_tokens`, `cost`, `currency`, `source`.
