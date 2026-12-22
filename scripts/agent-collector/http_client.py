from __future__ import annotations

import json
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from typing import Callable, Mapping

from .secrets_store import SecretRedactor


class EndpointPolicyError(ValueError):
    """Raised when a request violates the strict method/origin/path allow-list."""


class HttpRequestError(RuntimeError):
    """Redacted HTTP error raised after retries are exhausted."""

    def __init__(self, status: int | None, message: str) -> None:
        super().__init__(message)
        self.status = status


@dataclass(frozen=True)
class HttpResponse:
    status: int
    headers: Mapping[str, str]
    body: bytes

    def json(self) -> dict:
        return json.loads(self.body.decode("utf-8"))


TransportFn = Callable[[str, str, Mapping[str, str], bytes | None, float], HttpResponse]


class _NoRedirectHandler(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):  # type: ignore[override]
        raise urllib.error.HTTPError(req.full_url, code, f"Redirect blocked ({code})", headers, fp)


def default_transport(
    method: str,
    url: str,
    headers: Mapping[str, str],
    body: bytes | None,
    timeout: float,
) -> HttpResponse:
    opener = urllib.request.build_opener(_NoRedirectHandler())
    req = urllib.request.Request(url=url, data=body, headers=dict(headers), method=method)
    try:
        with opener.open(req, timeout=timeout) as resp:
            resp_headers = {k.lower(): v for k, v in resp.headers.items()}
            return HttpResponse(status=resp.status, headers=resp_headers, body=resp.read())
    except urllib.error.HTTPError as exc:
        resp_headers = {k.lower(): v for k, v in (exc.headers.items() if exc.headers else [])}
        data = exc.read() if exc.fp is not None else b""
        return HttpResponse(status=exc.code, headers=resp_headers, body=data)


class RetryingHttpClient:
    """
    HTTP client with:
      - strict retry on 429 / 5xx / transient network errors with exponential backoff
      - Retry-After header support
      - automatic redaction of all registered secrets from errors
    """

    RETRYABLE_STATUSES = {429, 500, 502, 503, 504}

    def __init__(
        self,
        *,
        redactor: SecretRedactor,
        transport: TransportFn | None = None,
        sleep_fn: Callable[[float], None] = time.sleep,
        max_attempts: int = 5,
        base_delay_seconds: float = 1.0,
        timeout_seconds: float = 30.0,
    ) -> None:
        self._redactor = redactor
        self._transport = transport or default_transport
        self._sleep = sleep_fn
        self._max_attempts = max(1, max_attempts)
        self._base_delay = base_delay_seconds
        self._timeout = timeout_seconds

    def request_json(
        self,
        method: str,
        url: str,
        *,
        headers: Mapping[str, str],
        body: bytes | None = None,
        allowed_endpoints: set[tuple[str, str, str]] | None = None,
    ) -> dict:
        method_upper = method.upper()
        parsed = urllib.parse.urlsplit(url)
        if allowed_endpoints is not None:
            key = (method_upper, parsed.netloc.lower(), parsed.path)
            if parsed.scheme != "https" or key not in allowed_endpoints:
                raise EndpointPolicyError(
                    f"Blocked request {method_upper} {parsed.scheme}://{parsed.netloc}{parsed.path}: "
                    "not in endpoint allow-list."
                )

        last_err: str = "Unknown request failure"
        last_status: int | None = None

        for attempt in range(1, self._max_attempts + 1):
            try:
                resp = self._transport(method_upper, url, headers, body, self._timeout)
            except (urllib.error.URLError, TimeoutError, OSError) as exc:
                last_status = None
                last_err = self._redactor.redact(f"Network error on {method_upper} {parsed.path}: {exc}")
                if attempt < self._max_attempts:
                    self._sleep(self._backoff_delay(attempt, None))
                    continue
                raise HttpRequestError(None, last_err) from None

            if 200 <= resp.status < 300:
                if not resp.body:
                    return {}
                return resp.json()

            last_status = resp.status
            snippet = self._redactor.redact(resp.body.decode("utf-8", errors="replace")[:300])
            last_err = f"HTTP {resp.status} from {parsed.netloc}{parsed.path}: {snippet}"

            if resp.status in self.RETRYABLE_STATUSES and attempt < self._max_attempts:
                retry_after = self._parse_retry_after(resp.headers.get("retry-after"))
                self._sleep(self._backoff_delay(attempt, retry_after))
                continue

            raise HttpRequestError(last_status, last_err)

        raise HttpRequestError(last_status, last_err)

    def _backoff_delay(self, attempt: int, retry_after: float | None) -> float:
        if retry_after is not None and retry_after >= 0:
            return min(retry_after, 60.0)
        return min(self._base_delay * (2 ** (attempt - 1)), 60.0)

    @staticmethod
    def _parse_retry_after(value: str | None) -> float | None:
        if not value:
            return None
        try:
            return float(value.strip())
        except ValueError:
            return None
