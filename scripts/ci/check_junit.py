#!/usr/bin/env python3
"""Fail when a JUnit XML report is incomplete, reports failures or skips.

Usage:
    python3 scripts/ci/check_junit.py artifacts/python-offline.xml
    python3 scripts/ci/check_junit.py --forbid-skipped artifacts/python-offline.xml

The Python CI gate uses this so a broken collection path cannot silently turn
the offline check into a no-op: pytest exits 0 even when every test was
skipped, so the guard reads the JUnit report and fails on zero executed tests,
on any failure or error (summary attributes or testcase elements), or, with
--forbid-skipped, on any skipped test. Subtest totals remain in the summary
attributes. Use --expected-results to compare the actual testcase count with an
independent value from report.json.

Exit codes: 0 when the report is acceptable, 1 when no test executed or a skip
is forbidden and present, 2 when the report cannot be read or parsed.
"""

from __future__ import annotations

import argparse
import sys
import xml.etree.ElementTree as ET


def totals(root: ET.Element) -> tuple[int, int, int, int]:
    tests = 0
    skipped = 0
    failed = 0
    suites = [root] if root.tag == "testsuite" else root.findall("testsuite")
    for suite in suites:
        try:
            tests += int(suite.get("tests") or 0)
            skipped += int(suite.get("skipped") or 0)
            failed += int(suite.get("failures") or 0) + int(suite.get("errors") or 0)
        except ValueError:
            return 0, 0, 1, 0
    cases = root.findall(".//testcase")
    failed += sum(1 for case in cases if case.find("failure") is not None or case.find("error") is not None)
    skipped = max(skipped, sum(1 for case in cases if case.find("skipped") is not None))
    return tests, skipped, failed, len(cases)


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("report", metavar="XML")
    parser.add_argument(
        "--forbid-skipped",
        action="store_true",
        help="fail when the report contains skipped tests",
    )
    parser.add_argument("--expected-results", type=int, help="require this number of testcase elements")
    args = parser.parse_args(argv[1:])

    try:
        root = ET.parse(args.report).getroot()
    except (OSError, ET.ParseError) as error:
        print(f"error: cannot read JUnit {args.report}: {error}", file=sys.stderr)
        return 2

    tests, skipped, failed, actual = totals(root)
    if tests == 0:
        print(f"FAIL: JUnit {args.report} executed no tests", file=sys.stderr)
        return 1
    if tests > 0 and actual == 0:
        print(f"FAIL: JUnit {args.report} has no testcase elements", file=sys.stderr)
        return 1
    if args.expected_results is not None and actual != args.expected_results:
        print(
            f"FAIL: JUnit {args.report} is incomplete: {actual} testcase elements, expected {args.expected_results}",
            file=sys.stderr,
        )
        return 1
    if failed:
        print(f"FAIL: JUnit {args.report} reports {failed} failure(s) or error(s)", file=sys.stderr)
        return 1
    if args.forbid_skipped and skipped > 0:
        print(
            f"FAIL: JUnit {args.report} reports {skipped} skipped test(s); skips are forbidden here",
            file=sys.stderr,
        )
        return 1

    print(f"OK: {tests} test(s) executed, {skipped} skipped ({args.report})")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
