#!/usr/bin/env python3
"""Copy the current README.md to docs/readme-history/README-v<version>.md before editing it."""
from __future__ import annotations

import re
import shutil
import sys
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]


def main() -> int:
    if len(sys.argv) != 2:
        print("usage: python tools/archive_readme.py <version>   e.g. 0.1.0-alpha.1", file=sys.stderr)
        return 2
    version = sys.argv[1].lstrip("v")
    if not re.fullmatch(r"\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?", version):
        print(f"'{version}' is not a semantic version", file=sys.stderr)
        return 2

    target = REPO / "docs" / "readme-history" / f"README-v{version}.md"
    if target.exists():
        print(f"{target.relative_to(REPO)} already exists; not overwriting", file=sys.stderr)
        return 1
    target.parent.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(REPO / "README.md", target)
    print(f"Saved {target.relative_to(REPO)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
