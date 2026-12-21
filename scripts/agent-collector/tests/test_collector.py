from __future__ import annotations

import datetime as dt
import importlib.util
import io
import json
import pathlib
import sys
import unittest
import urllib.parse
from decimal import Decimal


def _load_pkg():
    pkg_dir = pathlib.Path(__file__).resolve().parent.parent
    if "agent_collector" not in sys.modules:
        spec = importlib.util.spec_from_file_location(
            "agent_collector",
            pkg_dir / "__init__.py",
            submodule_search_locations=[str(pkg_dir)],
        )
        assert spec and spec.loader
        mod = importlib.util.module_from_spec(spec)
        sys.modules["agent_collector"] = mod
        spec.loader.exec_module(mod)


_load_pkg()

from agent_collector.adapters.anthropic_analytics import AnthropicAnalyticsAdapter  # noqa: E402
from agent_collector.collector import run_collector  # noqa: E402
from agent_collector.http_client import EndpointPolicyError, HttpResponse, RetryingHttpClient  # noqa: E402
from agent_collector.secrets_store import SecretRedactor  # noqa: E402


class FakeSecretStore:
    def __init__(self, secrets: dict[tuple[str, str], str]) -> None:
        self._secrets = secrets

    def get_secret(self, service: str, account: str) -> str:
        key = (service, account)
        if key not in self._secrets:
            raise RuntimeError(f"Missing fake secret {service}/{account}")
        return self._secrets[key]


class CollectorTests(unittest.TestCase):
    FAKE_ADMIN_KEY = "fake-anthropic-admin-key-for-unit-test-only"
    FAKE_INGEST_TOKEN = "asq_ing_fake_write_token_for_unit_test_only"

    def test_pagination_merges_usage_and_cost_and_converts_cents_to_usd(self) -> None:
        calls: list[tuple[str, str, dict[str, str]]] = []

        def fake_transport(method, url, headers, body, timeout):
            calls.append((method, url, dict(headers)))
            parsed = urllib.parse.urlsplit(url)
            qs = urllib.parse.parse_qs(parsed.query)
            page = qs.get("page", [None])[0]

            self.assertEqual(method, "GET")
            self.assertEqual(headers.get("anthropic-beta"), "analytics-usage-cost-2026-08-24")
            self.assertEqual(headers.get("anthropic-version"), "2026-10-21")
            self.assertEqual(headers.get("x-api-key"), self.FAKE_ADMIN_KEY)

            if parsed.path == "/v1/organizations/analytics/usage":
                if page is None:
                    payload = {
                        "data": [
                            {
                                "starting_at": "2026-12-19T00:00:00Z",
                                "ending_at": "2026-12-20T00:00:00Z",
                                "group": {"model": "claude-sonnet-4-5", "workspace_id": "wrkspc_alpha"},
                                "usage": {
                                    "uncached_input_tokens": 1000,
                                    "cache_creation": {
                                        "ephemeral_1h_input_tokens": 100,
                                        "ephemeral_5m_input_tokens": 200,
                                    },
                                    "cache_read_input_tokens": 3000,
                                    "output_tokens": 450,
                                },
                            }
                        ],
                        "has_more": True,
                        "next_page": "cursor_page_2",
                    }
                else:
                    self.assertEqual(page, "cursor_page_2")
                    payload = {
                        "data": [
                            {
                                "starting_at": "2026-12-20T00:00:00Z",
                                "ending_at": "2026-12-21T00:00:00Z",
                                "group": {"model": None, "workspace_id": None},
                                "usage": {
                                    "uncached_input_tokens": 500,
                                    "output_tokens": 120,
                                },
                            }
                        ],
                        "has_more": False,
                        "next_page": None,
                    }
                return HttpResponse(200, {}, json.dumps(payload).encode("utf-8"))

            if parsed.path == "/v1/organizations/analytics/cost":
                payload = {
                    "data": [
                        {
                            "starting_at": "2026-12-19T00:00:00Z",
                            "ending_at": "2026-12-20T00:00:00Z",
                            "group": {"model": "claude-sonnet-4-5", "workspace_id": "wrkspc_alpha"},
                            "cost": {
                                "amount": "41280.000000",  # 41280 cents == $412.80 USD
                                "currency": "USD",
                            },
                        }
                    ],
                    "has_more": False,
                    "next_page": None,
                }
                return HttpResponse(200, {}, json.dumps(payload).encode("utf-8"))

            raise AssertionError(f"Unexpected path: {parsed.path}")

        redactor = SecretRedactor()
        redactor.register(self.FAKE_ADMIN_KEY)
        client = RetryingHttpClient(redactor=redactor, transport=fake_transport, sleep_fn=lambda _: None)
        adapter = AnthropicAnalyticsAdapter(client)

        rows = adapter.collect(dt.date(2026, 12, 19), dt.date(2026, 12, 20), self.FAKE_ADMIN_KEY)
        self.assertEqual(len(rows), 2)

        first = rows[0]
        self.assertEqual(first.date, "2026-12-19")
        self.assertEqual(first.vendor, "anthropic")
        self.assertEqual(first.workspace, "wrkspc_alpha")
        self.assertEqual(first.model, "claude-sonnet-4-5")
        self.assertEqual(first.input_tokens, 1000)
        self.assertEqual(first.output_tokens, 450)
        self.assertEqual(first.cached_tokens, 3300)
        self.assertEqual(first.cost, Decimal("412.800000"))
        self.assertEqual(first.currency, "USD")
        self.assertEqual(first.source, "anthropic-analytics-api")

        # Missing fields stay None (JSON null)
        second = rows[1]
        self.assertEqual(second.date, "2026-12-20")
        self.assertIsNone(second.workspace)
        self.assertIsNone(second.model)
        self.assertIsNone(second.cached_tokens)
        self.assertIsNone(second.cost)
        self.assertIsNone(second.currency)

    def test_retries_with_backoff_and_retry_after(self) -> None:
        attempts = 0
        sleeps: list[float] = []

        def flaky_transport(method, url, headers, body, timeout):
            nonlocal attempts
            attempts += 1
            if attempts == 1:
                return HttpResponse(429, {"retry-after": "2"}, b'{"error":"rate limited"}')
            if attempts == 2:
                return HttpResponse(503, {}, b'{"error":"temporary"}')
            return HttpResponse(200, {}, b'{"data":[],"has_more":false}')

        redactor = SecretRedactor()
        client = RetryingHttpClient(
            redactor=redactor,
            transport=flaky_transport,
            sleep_fn=sleeps.append,
            base_delay_seconds=1.0,
        )
        adapter = AnthropicAnalyticsAdapter(client)
        rows = adapter.collect(dt.date(2026, 12, 20), dt.date(2026, 12, 20), self.FAKE_ADMIN_KEY)
        self.assertEqual(rows, [])
        self.assertEqual(sleeps, [2.0, 2.0])  # Retry-After=2s on 429, then 1.0 * 2^(2-1) = 2s on 503

    def test_backfill_splits_ranges_over_31_days_into_valid_windows(self) -> None:
        windows: list[tuple[str, str, str]] = []

        def capture_transport(method, url, headers, body, timeout):
            parsed = urllib.parse.urlsplit(url)
            qs = urllib.parse.parse_qs(parsed.query)
            windows.append((parsed.path, qs["starting_at"][0], qs["ending_at"][0]))
            return HttpResponse(200, {}, b'{"data":[],"has_more":false}')

        redactor = SecretRedactor()
        client = RetryingHttpClient(redactor=redactor, transport=capture_transport, sleep_fn=lambda _: None)
        adapter = AnthropicAnalyticsAdapter(client)

        # 65 inclusive days (2026-09-01 to 2026-11-04) -> 3 chunks (31 + 31 + 3)
        adapter.collect(dt.date(2026, 9, 1), dt.date(2026, 11, 4), self.FAKE_ADMIN_KEY)

        usage_windows = [(s, e) for p, s, e in windows if p.endswith("/usage")]
        cost_windows = [(s, e) for p, s, e in windows if p.endswith("/cost")]
        self.assertEqual(len(usage_windows), 3)
        self.assertEqual(usage_windows, cost_windows)
        self.assertEqual(usage_windows[0], ("2026-09-01T00:00:00Z", "2026-10-02T00:00:00Z"))
        self.assertEqual(usage_windows[1], ("2026-10-02T00:00:00Z", "2026-11-02T00:00:00Z"))
        self.assertEqual(usage_windows[2], ("2026-11-02T00:00:00Z", "2026-11-05T00:00:00Z"))

    def test_enforces_only_get_to_two_anthropic_analytics_endpoints(self) -> None:
        redactor = SecretRedactor()
        client = RetryingHttpClient(redactor=redactor, transport=lambda *a: HttpResponse(200, {}, b"{}"))
        allowed = AnthropicAnalyticsAdapter.ALLOWED_ENDPOINTS

        with self.assertRaises(EndpointPolicyError):
            client.request_json("POST", "https://api.anthropic.com/v1/organizations/analytics/usage", headers={}, allowed_endpoints=allowed)
        with self.assertRaises(EndpointPolicyError):
            client.request_json("GET", "https://api.anthropic.com/v1/messages", headers={}, allowed_endpoints=allowed)
        with self.assertRaises(EndpointPolicyError):
            client.request_json("GET", "https://evil.example/v1/organizations/analytics/usage", headers={}, allowed_endpoints=allowed)

    def test_failure_alert_exits_nonzero_and_never_leaks_secrets(self) -> None:
        store = FakeSecretStore(
            {
                ("assayerhq.anthropic.admin_key", "default"): self.FAKE_ADMIN_KEY,
                ("assayerhq.ingest.token", "default"): self.FAKE_INGEST_TOKEN,
            }
        )

        def leaking_error_transport(method, url, headers, body, timeout):
            # Simulate an upstream error that echoes back the secret
            return HttpResponse(
                401,
                {},
                f"Unauthorized key {self.FAKE_ADMIN_KEY} rejected".encode("utf-8"),
            )

        stdout = io.StringIO()
        stderr = io.StringIO()
        code = run_collector(
            ["--vendor", "anthropic", "--days", "1", "--ingest-url", "https://assayer.example/api/agent-activity/ingest"],
            secret_store=store,
            transport=leaking_error_transport,
            sleep_fn=lambda _: None,
            today_utc=dt.date(2026, 12, 21),
            stdout=stdout,
            stderr=stderr,
        )
        self.assertEqual(code, 1)
        combined = stdout.getvalue() + stderr.getvalue()
        self.assertIn("[REDACTED]", combined)
        self.assertNotIn(self.FAKE_ADMIN_KEY, combined)
        self.assertNotIn(self.FAKE_INGEST_TOKEN, combined)

    def test_end_to_end_push_sends_normalised_rows_with_write_token(self) -> None:
        store = FakeSecretStore(
            {
                ("assayerhq.anthropic.admin_key", "default"): self.FAKE_ADMIN_KEY,
                ("assayerhq.ingest.token", "default"): self.FAKE_INGEST_TOKEN,
            }
        )
        pushed_bodies: list[dict] = []

        def transport(method, url, headers, body, timeout):
            if "api.anthropic.com" in url and "/usage" in url:
                return HttpResponse(
                    200,
                    {},
                    json.dumps(
                        {
                            "data": [
                                {
                                    "starting_at": "2026-12-20T00:00:00Z",
                                    "ending_at": "2026-12-21T00:00:00Z",
                                    "group": {"model": "claude-sonnet-4-5", "workspace_id": "wrkspc_1"},
                                    "usage": {"uncached_input_tokens": 200, "output_tokens": 50},
                                }
                            ],
                            "has_more": False,
                        }
                    ).encode("utf-8"),
                )
            if "api.anthropic.com" in url and "/cost" in url:
                return HttpResponse(200, {}, b'{"data":[],"has_more":false}')
            if "assayer.example/api/agent-activity/ingest" in url:
                self.assertEqual(method, "POST")
                self.assertEqual(headers.get("Authorization"), f"Bearer {self.FAKE_INGEST_TOKEN}")
                # Vendor Admin key must never be sent to AssayerHQ
                self.assertNotIn(self.FAKE_ADMIN_KEY, str(headers))
                self.assertNotIn(self.FAKE_ADMIN_KEY, body.decode("utf-8"))
                pushed_bodies.append(json.loads(body.decode("utf-8")))
                return HttpResponse(
                    200,
                    {},
                    json.dumps({"accepted": True, "import_key": "00000000-0000-0000-0000-000000000001", "runs_upserted": 1, "costs_upserted": 1}).encode("utf-8"),
                )
            raise AssertionError(f"Unexpected request: {method} {url}")

        stdout = io.StringIO()
        stderr = io.StringIO()
        code = run_collector(
            ["--vendor", "anthropic", "--days", "1", "--ingest-url", "https://assayer.example/api/agent-activity/ingest"],
            secret_store=store,
            transport=transport,
            sleep_fn=lambda _: None,
            today_utc=dt.date(2026, 12, 21),
            stdout=stdout,
            stderr=stderr,
        )
        self.assertEqual(code, 0, stderr.getvalue())
        self.assertEqual(len(pushed_bodies), 1)
        row = pushed_bodies[0]["rows"][0]
        self.assertEqual(
            set(row.keys()),
            {"date", "vendor", "workspace", "model", "input_tokens", "output_tokens", "cached_tokens", "cost", "currency", "source"},
        )
        self.assertIsNone(row["cost"])
        self.assertNotIn(self.FAKE_ADMIN_KEY, stdout.getvalue())
        self.assertNotIn(self.FAKE_INGEST_TOKEN, stdout.getvalue())


if __name__ == "__main__":
    unittest.main()
