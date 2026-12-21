from __future__ import annotations

from dataclasses import dataclass
from decimal import Decimal
from typing import Any


@dataclass(frozen=True)
class NormalisedUsageRow:
    """One normalised daily usage/cost record. Missing values stay None (JSON null)."""

    date: str
    vendor: str
    workspace: str | None = None
    model: str | None = None
    input_tokens: int | None = None
    output_tokens: int | None = None
    cached_tokens: int | None = None
    cost: Decimal | None = None
    currency: str | None = None
    source: str | None = None

    def to_dict(self) -> dict[str, Any]:
        return {
            "date": self.date,
            "vendor": self.vendor,
            "workspace": self.workspace,
            "model": self.model,
            "input_tokens": self.input_tokens,
            "output_tokens": self.output_tokens,
            "cached_tokens": self.cached_tokens,
            "cost": float(self.cost) if self.cost is not None else None,
            "currency": self.currency,
            "source": self.source,
        }
