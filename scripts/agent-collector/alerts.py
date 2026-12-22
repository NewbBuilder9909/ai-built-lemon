from __future__ import annotations

import datetime as dt
import json
import os
import subprocess
import sys
import urllib.request

from .secrets_store import SecretRedactor


def emit_failure_alert(
    message: str,
    *,
    redactor: SecretRedactor,
    webhook_url: str | None = None,
    alert_command: str | None = None,
    stderr=None,
) -> str:
    """
    Emits a local failure alert without ever including secrets:
      1. Always writes a clear redacted error to stderr.
      2. Optionally POSTs a redacted JSON summary to a webhook URL.
      3. Optionally invokes a local notification command with ASSAYER_ALERT_MESSAGE.
    """
    safe_message = redactor.redact(message)
    err_stream = stderr if stderr is not None else sys.stderr
    print(f"[AssayerHQ Collector ERROR] {safe_message}", file=err_stream)

    if webhook_url:
        payload = json.dumps(
            {
                "collector": "assayerhq-agent-collector",
                "status": "failed",
                "timestamp_utc": dt.datetime.now(dt.timezone.utc).isoformat(),
                "error": safe_message,
            }
        ).encode("utf-8")
        try:
            req = urllib.request.Request(
                webhook_url,
                data=payload,
                headers={"Content-Type": "application/json", "User-Agent": "AssayerHQ-Collector/1.0"},
                method="POST",
            )
            with urllib.request.urlopen(req, timeout=10):
                pass
        except Exception as exc:
            print(f"[AssayerHQ Collector WARN] Failed to deliver alert webhook: {redactor.redact(str(exc))}", file=err_stream)

    if alert_command:
        env = dict(os.environ)
        env["ASSAYER_ALERT_MESSAGE"] = safe_message
        try:
            subprocess.run(alert_command, shell=True, env=env, check=False, timeout=15)
        except Exception as exc:
            print(f"[AssayerHQ Collector WARN] Failed to run alert command: {redactor.redact(str(exc))}", file=err_stream)

    return safe_message
