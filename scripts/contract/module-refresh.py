#!/usr/bin/env python3
"""Refresh a checked-out client using an explicitly chosen API revision."""

import argparse
from importlib.util import module_from_spec, spec_from_file_location
from pathlib import Path
import subprocess
import sys


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ref", required=True)
    parser.add_argument("--module", action="append", default=[])
    args = parser.parse_args()
    here = Path(__file__).resolve().parent
    spec = spec_from_file_location("inputs", here / "module-input.py")
    inputs = module_from_spec(spec)
    spec.loader.exec_module(inputs)
    targets = [item for module in args.module for item in ("--module", module)]
    subprocess.run([sys.executable, str(here / "module-input.py"), "refresh",
                    "--ref", args.ref, *targets], check=True)
    subprocess.run([sys.executable, str(here / "module-codegen.py"), "update"], check=True)
    subprocess.run([sys.executable, str(here / "module-input.py"), "verify"], check=True)
    subprocess.run([sys.executable, str(here / "module-codegen.py"), "check"], check=True)


if __name__ == "__main__":
    main()
