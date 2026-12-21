from __future__ import annotations

import datetime as dt
import urllib.parse
from decimal import Decimal, InvalidOperation
from typing import Any

from ..http_client import RetryingHttpClient
from ..models import NormalisedUsageRow
from .base import VendorAdapter


class AnthropicAnalyticsAdapter(VendorAdapter):
    """
    Anthropic Usage and Cost Analytics API (beta) adapter.

    Official docs (checked on platform.claude.com):
      - GET https://api.anthropic.com/v1/organizations/analytics/usage
      - GET https://api.anthropic.com/v1/organizations/analytics/cost
      - Required headers:
          anthropic-beta: analytics-usage-cost-2026-08-24
          anthropic-version: 2026-10-21
          x-api-key: <Admin API key or read:analytics key>
      - Date limits: starting_at >= 2026-01-01T00:00:00Z, at most 31 days per request.
      - Cost amounts are returned as decimal strings in cents with 6 decimal places
        (e.g. "41280.000000" == $412.80 USD), so we divide by 100 using exact Decimal.
    """

    vendor_id = "anthropic"
    source_name = "anthropic-analytics-api"
    default_secret_service = "assayerhq.anthropic.admin_key"

    API_HOST = "api.anthropic.com"
    USAGE_PATH = "/v1/organizations/analytics/usage"
    COST_PATH = "/v1/organizations/analytics/cost"
    BETA_HEADER = "analytics-usage-cost-2026-08-24"
    API_VERSION = "2026-10-21"
    MAX_DAYS_PER_REQUEST = 31
    MIN_SUPPORTED_DATE = dt.date(2026, 1, 1)

    ALLOWED_ENDPOINTS = {
        ("GET", API_HOST, USAGE_PATH),
        ("GET", API_HOST, COST_PATH),
    }

    def __init__(self, http_client: RetryingHttpClient, page_limit: int = 1000) -> None:
        self._http = http_client
        self._page_limit = max(1, min(page_limit, 1000))

    def collect(
        self,
        start_date: dt.date,
        end_date: dt.date,
        vendor_secret: str,
    ) -> list[NormalisedUsageRow]:
        if end_date < start_date:
            raise ValueError("end_date must be on or after start_date.")
        if start_date < self.MIN_SUPPORTED_DATE:
            raise ValueError(
                f"Anthropic Analytics API requires starting_at on or after {self.MIN_SUPPORTED_DATE.isoformat()}."
            )

        headers = {
            "x-api-key": vendor_secret,
            "anthropic-version": self.API_VERSION,
            "anthropic-beta": self.BETA_HEADER,
            "Accept": "application/json",
            "User-Agent": "AssayerHQ-Collector/1.0",
        }

        merged: dict[tuple[str, str | None, str | None], dict[str, Any]] = {}

        for chunk_start, chunk_end_exclusive in self._chunk_date_range(start_date, end_date):
            starting_at = f"{chunk_start.isoformat()}T00:00:00Z"
            ending_at = f"{chunk_end_exclusive.isoformat()}T00:00:00Z"

            for row in self._fetch_all_pages(self.USAGE_PATH, starting_at, ending_at, headers):
                self._merge_usage_row(merged, row)

            for row in self._fetch_all_pages(self.COST_PATH, starting_at, ending_at, headers):
                self._merge_cost_row(merged, row)

        results: list[NormalisedUsageRow] = []
        for (day, workspace, model), agg in sorted(
            merged.items(),
            key=lambda item: (item[0][0], item[0][1] or "", item[0][2] or ""),
        ):
            results.append(
                NormalisedUsageRow(
                    date=day,
                    vendor=self.vendor_id,
                    workspace=workspace,
                    model=model,
                    input_tokens=agg["input_tokens"],
                    output_tokens=agg["output_tokens"],
                    cached_tokens=agg["cached_tokens"],
                    cost=agg["cost"],
                    currency=agg["currency"],
                    source=self.source_name,
                )
            )
        return results

    def _fetch_all_pages(
        self,
        path: str,
        starting_at: str,
        ending_at: str,
        headers: dict[str, str],
    ) -> list[dict[str, Any]]:
        rows: list[dict[str, Any]] = []
        next_page: str | None = None

        while True:
            params: list[tuple[str, str]] = [
                ("starting_at", starting_at),
                ("ending_at", ending_at),
                ("time_bucket_width", "1d"),
                ("group_by[]", "model"),
                ("group_by[]", "workspace_id"),
                ("order_by", "time"),
                ("order", "asc"),
                ("limit", str(self._page_limit)),
            ]
            if next_page:
                params.append(("page", next_page))

            query = urllib.parse.urlencode(params)
            url = f"https://{self.API_HOST}{path}?{query}"
            payload = self._http.request_json(
                "GET",
                url,
                headers=headers,
                allowed_endpoints=self.ALLOWED_ENDPOINTS,
            )

            data = payload.get("data")
            if isinstance(data, list):
                rows.extend(item for item in data if isinstance(item, dict))

            has_more = bool(payload.get("has_more"))
            cursor = payload.get("next_page")
            if has_more and isinstance(cursor, str) and cursor:
                next_page = cursor
            else:
                break

        return rows

    @classmethod
    def _chunk_date_range(
        cls, start_date: dt.date, end_date_inclusive: dt.date
    ) -> list[tuple[dt.date, dt.date]]:
        chunks: list[tuple[dt.date, dt.date]] = []
        cursor = start_date
        end_exclusive = end_date_inclusive + dt.timedelta(days=1)
        while cursor < end_exclusive:
            chunk_end = min(cursor + dt.timedelta(days=cls.MAX_DAYS_PER_REQUEST), end_exclusive)
            chunks.append((cursor, chunk_end))
            cursor = chunk_end
        return chunks

    @staticmethod
    def _row_key(row: dict[str, Any]) -> tuple[str, str | None, str | None] | None:
        starting_at = row.get("starting_at")
        if not isinstance(starting_at, str) or len(starting_at) < 10:
            return None
        day = starting_at[:10]
        group = row.get("group") if isinstance(row.get("group"), dict) else {}
        workspace = group.get("workspace_id")
        model = group.get("model")
        workspace_clean = workspace.strip() if isinstance(workspace, str) and workspace.strip() else None
        model_clean = model.strip() if isinstance(model, str) and model.strip() else None
        return (day, workspace_clean, model_clean)

    @staticmethod
    def _ensure_bucket(
        merged: dict[tuple[str, str | None, str | None], dict[str, Any]],
        key: tuple[str, str | None, str | None],
    ) -> dict[str, Any]:
        return merged.setdefault(
            key,
            {
                "input_tokens": None,
                "output_tokens": None,
                "cached_tokens": None,
                "cost": None,
                "currency": None,
            },
        )

    @classmethod
    def _merge_usage_row(
        cls,
        merged: dict[tuple[str, str | None, str | None], dict[str, Any]],
        row: dict[str, Any],
    ) -> None:
        key = cls._row_key(row)
        if key is None:
            return
        usage = row.get("usage")
        if not isinstance(usage, dict):
            return

        agg = cls._ensure_bucket(merged, key)
        in_tok = cls._opt_int(usage.get("uncached_input_tokens"))
        out_tok = cls._opt_int(usage.get("output_tokens"))

        cache_read = cls._opt_int(usage.get("cache_read_input_tokens"))
        cache_creation = usage.get("cache_creation") if isinstance(usage.get("cache_creation"), dict) else {}
        cache_1h = cls._opt_int(cache_creation.get("ephemeral_1h_input_tokens"))
        cache_5m = cls._opt_int(cache_creation.get("ephemeral_5m_input_tokens"))

        cache_parts = [v for v in (cache_read, cache_1h, cache_5m) if v is not None]
        cached_tok = sum(cache_parts) if cache_parts else None

        agg["input_tokens"] = cls._add_opt_int(agg["input_tokens"], in_tok)
        agg["output_tokens"] = cls._add_opt_int(agg["output_tokens"], out_tok)
        agg["cached_tokens"] = cls._add_opt_int(agg["cached_tokens"], cached_tok)

    @classmethod
    def _merge_cost_row(
        cls,
        merged: dict[tuple[str, str | None, str | None], dict[str, Any]],
        row: dict[str, Any],
    ) -> None:
        key = cls._row_key(row)
        if key is None:
            return
        cost_obj = row.get("cost")
        if not isinstance(cost_obj, dict):
            return

        agg = cls._ensure_bucket(merged, key)
        cents_raw = cost_obj.get("amount")
        usd_amount = cls._cents_string_to_units(cents_raw)
        if usd_amount is not None:
            agg["cost"] = usd_amount if agg["cost"] is None else (agg["cost"] + usd_amount)

        currency = cost_obj.get("currency")
        if isinstance(currency, str) and currency.strip():
            agg["currency"] = currency.strip().upper()

    @staticmethod
    def _opt_int(value: Any) -> int | None:
        if value is None or isinstance(value, bool):
            return None
        if isinstance(value, int):
            return value
        if isinstance(value, str) and value.strip().isdigit():
            return int(value.strip())
        return None

    @staticmethod
    def _add_opt_int(existing: int | None, incoming: int | None) -> int | None:
        if incoming is None:
            return existing
        return incoming if existing is None else existing + incoming

    @staticmethod
    def _cents_string_to_units(raw: Any) -> Decimal | None:
        if raw is None:
            return None
        try:
            cents = Decimal(str(raw).strip())
        except (InvalidOperation, ValueError):
            return None
        return (cents / Decimal("100")).quantize(Decimal("0.000001"))
