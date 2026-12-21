#!/usr/bin/env python3
"""Entry point for running the local AssayerHQ collector directly: python3 scripts/agent-collector/run.py ..."""
from __future__ import annotations

import importlib.util
import pathlib
import sys


def _load_collector():
    pkg_dir = pathlib.Path(__file__).resolve().parent
    spec = importlib.util.spec_from_file_location(
        "agent_collector",
        pkg_dir / "__init__.py",
        submodule_search_locations=[str(pkg_dir)],
    )
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    sys.modules["agent_collector"] = module
    spec.loader.exec_module(module)
    from agent_collector.collector import main  # type: ignore[import-not-found]
    return main


if __name__ == "__main__":
    _load_collector()()
