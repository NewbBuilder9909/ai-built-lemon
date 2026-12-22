#!/usr/bin/env python3
"""
AssayerHQ local agent activity collector.

Runs on the operator's own machine on a daily schedule (or manually for backfill).
Reads vendor Admin API keys and the AssayerHQ write-only ingest token strictly
from the local OS secrets store — never from code, the repo, logs, CLI flags,
or the AssayerHQ server.
"""
from __future__ import annotations

import argparse
import datetime as dt
import json
import sys
import urllib.parse
from typing import Sequence

from .adapters.anthropic_analytics import AnthropicAnalyticsAdapter
from .adapters.base import VendorAdapter
from .alerts import emit_failure_alert
from .http_client import RetryingHttpClient, TransportFn
from .models import NormalisedUsageRow
from .secrets_store import OsSecretStore, SecretRedactor, SecretStore


def build_adapter(vendor: str, http_client: RetryingHttpClient) -> VendorAdapter:
    adapters: dict[str, type[VendorAdapter]] = {
        "anthropic": AnthropicAnalyticsAdapter,
    }
    key = vendor.strip().lower()
    if key not in adapters:
        supported = ", ".join(sorted(adapters))
        raise ValueError(f"Unsupported vendor '{vendor}'. Supported adapters: {supported}.")
    return adapters[key](http_client)  # type: ignore[call-arg]


def push_rows(
    http_client: RetryingHttpClient,
    ingest_url: str,
    ingest_token: str,
    source_name: str,
    rows: list[NormalisedUsageRow],
) -> dict:
    parsed = urllib.parse.urlsplit(ingest_url)
    if parsed.scheme not in ("https", "http"):
        raise ValueError("ingest_url must be an http:// or https:// URL.")
    if parsed.scheme == "http" and parsed.hostname not in ("localhost", "127.0.0.1"):
        raise ValueError("Refusing to send ingest token over plain HTTP to a non-localhost host.")

    payload = {
        "source": source_name,
        "as_of_utc": dt.datetime.now(dt.timezone.utc).replace(microsecond=0).isoformat().replace("+00:00", "Z"),
        "rows": [r.to_dict() for r in rows],
    }
    body = json.dumps(payload).encode("utf-8")
    headers = {
        "Authorization": f"Bearer {ingest_token}",
        "Content-Type": "application/json",
        "Accept": "application/json",
        "User-Agent": "AssayerHQ-Collector/1.0",
    }
    return http_client.request_json("POST", ingest_url, headers=headers, body=body)


def parse_args(argv: Sequence[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Collect AI vendor usage/cost locally and push normalised rows to AssayerHQ."
    )
    parser.add_argument("--vendor", default="anthropic", help="Vendor adapter to run (default: anthropic).")
    parser.add_argument("--days", type=int, default=2, help="Number of trailing UTC days to collect (default: 2).")
    parser.add_argument("--from", dest="from_date", help="Backfill start date (YYYY-MM-DD, inclusive).")
    parser.add_argument("--to", dest="to_date", help="Backfill end date (YYYY-MM-DD, inclusive).")
    parser.add_argument("--ingest-url", help="AssayerHQ ingest URL (e.g. https://assayer.example/api/agent-activity/ingest).")
    parser.add_argument("--key-service", help="OS secrets store service name for the vendor Admin key.")
    parser.add_argument("--key-account", default="default", help="OS secrets store account name for the vendor Admin key.")
    parser.add_argument("--token-service", default="assayerhq.ingest.token", help="OS secrets store service name for the AssayerHQ ingest token.")
    parser.add_argument("--token-account", default="default", help="OS secrets store account name for the AssayerHQ ingest token.")
    parser.add_argument("--dry-run", action="store_true", help="Print normalised rows as JSON without pushing to AssayerHQ.")
    parser.add_argument("--alert-webhook", help="Optional webhook URL to POST a redacted error summary if the run fails.")
    parser.add_argument("--alert-command", help="Optional local notification command to run if the run fails.")
    return parser.parse_args(argv)


def resolve_date_range(args: argparse.Namespace, today_utc: dt.date | None = None) -> tuple[dt.date, dt.date]:
    today = today_utc or dt.datetime.now(dt.timezone.utc).date()
    if args.from_date or args.to_date:
        if not args.from_date:
            raise ValueError("--from is required when --to is specified.")
        start = dt.date.fromisoformat(args.from_date)
        end = dt.date.fromisoformat(args.to_date) if args.to_date else today
        return start, end
    if args.days < 1:
        raise ValueError("--days must be at least 1.")
    return today - dt.timedelta(days=args.days - 1), today


def run_collector(
    argv: Sequence[str] | None = None,
    *,
    secret_store: SecretStore | None = None,
    transport: TransportFn | None = None,
    sleep_fn=None,
    today_utc: dt.date | None = None,
    stdout=None,
    stderr=None,
) -> int:
    out_stream = stdout if stdout is not None else sys.stdout
    err_stream = stderr if stderr is not None else sys.stderr
    redactor = SecretRedactor()
    args = parse_args(argv)

    try:
        store = secret_store or OsSecretStore()
        http_client = RetryingHttpClient(
            redactor=redactor,
            transport=transport,
            sleep_fn=sleep_fn or __import__("time").sleep,
        )
        adapter = build_adapter(args.vendor, http_client)
        start_date, end_date = resolve_date_range(args, today_utc=today_utc)

        key_service = args.key_service or adapter.default_secret_service
        vendor_secret = store.get_secret(key_service, args.key_account)
        redactor.register(vendor_secret)

        rows = adapter.collect(start_date, end_date, vendor_secret)

        if args.dry_run:
            print(json.dumps([r.to_dict() for r in rows], indent=2), file=out_stream)
            return 0

        if not args.ingest_url:
            raise ValueError("--ingest-url is required unless --dry-run is set.")

        if not rows:
            print(
                f"No usage or cost rows returned for {adapter.vendor_id} between {start_date.isoformat()} and {end_date.isoformat()}.",
                file=out_stream,
            )
            return 0

        ingest_token = store.get_secret(args.token_service, args.token_account)
        redactor.register(ingest_token)

        result = push_rows(http_client, args.ingest_url, ingest_token, adapter.source_name, rows)
        print(
            f"Pushed {len(rows)} normalised row(s) for {adapter.vendor_id} ({start_date.isoformat()} to {end_date.isoformat()}): "
            f"runs_upserted={result.get('runs_upserted')}, costs_upserted={result.get('costs_upserted')}.",
            file=out_stream,
        )
        return 0
    except Exception as exc:
        emit_failure_alert(
            str(exc),
            redactor=redactor,
            webhook_url=args.alert_webhook,
            alert_command=args.alert_command,
            stderr=err_stream,
        )
        return 1


def main() -> None:
    raise SystemExit(run_collector())


if __name__ == "__main__":
    main()
