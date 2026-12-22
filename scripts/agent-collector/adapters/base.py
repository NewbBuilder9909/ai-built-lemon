from __future__ import annotations

import datetime as dt
from abc import ABC, abstractmethod

from ..models import NormalisedUsageRow


class VendorAdapter(ABC):
    """One adapter per AI vendor. Produces normalised daily rows."""

    vendor_id: str
    source_name: str
    default_secret_service: str
    default_secret_account: str = "default"

    @abstractmethod
    def collect(
        self,
        start_date: dt.date,
        end_date: dt.date,
        vendor_secret: str,
    ) -> list[NormalisedUsageRow]:
        """Collect normalised usage/cost rows for [start_date, end_date] inclusive."""
