"""Run one part of the backend tests with the built xUnit v3 executable."""
import argparse
from pathlib import Path
import subprocess
import tempfile
import xml.etree.ElementTree as ET


def select_methods(listing, part, total):
    if not 1 <= part <= total:
        raise SystemExit("Invalid test part")
    methods = sorted({line.strip() for line in listing.splitlines() if line.strip()})
    selected = methods[part - 1::total]
    if not selected:
        raise SystemExit("No test methods found for this part")
    return selected


def verify(selected, report):
    # A theory can have several test cases with the same method name.
    seen = set()
    for test in report.iter("test"):
        method = test.attrib["type"] + "." + test.attrib["method"]
        if test.attrib["result"] != "Pass":
            raise SystemExit(f"{method} returned {test.attrib['result']}")
        seen.add(method)
    expected = set(selected)
    if seen != expected:
        raise SystemExit(f"Missing methods: {sorted(expected - seen)}. Unexpected methods: {sorted(seen - expected)}")


def run(executable, part, total):
    listing = subprocess.check_output([executable, "-list", "methods", "-noLogo", "-noColor"], text=True)
    selected = select_methods(listing, part, total)
    print(f"Running part {part} of {total} ({len(selected)} methods)", flush=True)
    filters = [arg for method in selected for arg in ("-method", method)]
    with tempfile.TemporaryDirectory() as folder:
        result = Path(folder) / "results.xml"
        subprocess.run([executable, *filters, "-xml", result], check=True)
        verify(selected, ET.parse(result))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("part", type=int)
    parser.add_argument("total", type=int)
    args = parser.parse_args()
    run(args.executable, args.part, args.total)
