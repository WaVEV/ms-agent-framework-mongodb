"""Print CI requirements and runtime minimum constraints from pyproject.toml."""

from __future__ import annotations

import argparse
import re
import tomllib
from pathlib import Path
from typing import Any

_MANIFEST = Path(__file__).resolve().parents[1] / "pyproject.toml"


def _project(manifest: Path) -> dict[str, Any]:
    with manifest.open("rb") as file:
        return tomllib.load(file)["project"]


def minimum_runtime_pins(manifest: Path = _MANIFEST) -> dict[str, str]:
    """Return the exact, inclusive minimum for each runtime dependency."""
    from packaging.requirements import Requirement
    from packaging.version import Version

    pins: dict[str, str] = {}
    for entry in _project(manifest)["dependencies"]:
        requirement = Requirement(entry)
        minimum = max(
            (Version(spec.version) for spec in requirement.specifier if spec.operator == ">="),
            default=None,
        )
        if (
            minimum is None
            or not requirement.specifier.contains(minimum)
            or requirement.marker is not None
            or requirement.extras
        ):
            raise ValueError(f"runtime dependency must declare an inclusive minimum: {entry}")
        pins[requirement.name] = str(minimum)
    return pins


def minimum_constraints(pins: dict[str, str]) -> str:
    return "\n".join(f"{name}=={version}" for name, version in pins.items())


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    choices = parser.add_mutually_exclusive_group(required=True)
    choices.add_argument("--dev", metavar="PACKAGE", nargs="+")
    choices.add_argument("--minimum-runtime", action="store_true")
    args = parser.parse_args()
    if args.minimum_runtime:
        print(minimum_constraints(minimum_runtime_pins()))
    else:
        # This command must work before packaging is installed.
        dependencies = {
            re.split(r"[<>=!~;\[\s]", entry, maxsplit=1)[0]: entry
            for entry in _project(_MANIFEST)["optional-dependencies"]["dev"]
        }
        missing = set(args.dev) - dependencies.keys()
        if missing:
            parser.error(f"dependencies missing from the dev extra: {', '.join(sorted(missing))}")
        print("\n".join(dependencies[name] for name in args.dev))


if __name__ == "__main__":
    main()
