#!/usr/bin/env python3
"""Fail when a TRX test report contains no executed tests, failures or skips.

Usage:
    python3 scripts/ci/check_trx.py artifacts/test-results/unit.trx
    python3 scripts/ci/check_trx.py --forbid-skipped artifacts/test-results/integration.trx

The CI gates use this so a broken test filter cannot silently turn a test job
into a no-op, and so the integration job can prove that no test was skipped.
VSTest writes skipped tests as `UnitTestResult outcome="NotExecuted"` and keeps
`Counters@notExecuted` at 0, so this script counts the results themselves rather
than trusting the counters. Any result without Passed or NotExecuted fails the
gate, as do failure counters (failed, error, timeout, aborted, inconclusive)
that contradict the results.

Exit codes: 0 when the report is acceptable, 1 when no test executed or a skip
is forbidden and present, 2 when the TRX cannot be read or parsed.
"""

from __future__ import annotations

import argparse
import sys
import xml.etree.ElementTree as ET

_NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
_NOT_EXECUTED = "NotExecuted"
_PASSED = "Passed"
_FAILURE_COUNTERS = ("failed", "error", "timeout", "aborted", "inconclusive")


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("report", metavar="TRX")
    parser.add_argument(
        "--forbid-skipped",
        action="store_true",
        help="fail when the report contains skipped tests",
    )
    parser.add_argument("--expected-results", type=int, help="require this number of UnitTestResult elements")
    args = parser.parse_args(argv[1:])

    try:
        root = ET.parse(args.report).getroot()
    except (OSError, ET.ParseError) as error:
        print(f"error: cannot read TRX {args.report}: {error}", file=sys.stderr)
        return 2

    results = root.findall(".//t:UnitTestResult", _NS)
    skipped = sum(1 for result in results if result.get("outcome") == _NOT_EXECUTED)
    failed = sum(1 for result in results if result.get("outcome") not in (_PASSED, _NOT_EXECUTED))
    declared = 0
    counters = root.find(".//t:Counters", _NS)
    if counters is not None:
        try:
            declared = sum(int(counters.get(key) or 0) for key in _FAILURE_COUNTERS)
        except ValueError:
            declared = 1
    executed = len(results) - skipped
    passed = sum(1 for result in results if result.get("outcome") == _PASSED)
    summary_mismatch = False
    if counters is not None:
        try:
            summary_mismatch = (
                int(counters.get("total") or 0) != len(results)
                or int(counters.get("executed") or 0) != executed
                or counters.get("passed") is not None and int(counters.get("passed") or 0) != passed
            )
        except ValueError:
            declared = 1
    if executed == 0:
        print(f"FAIL: TRX {args.report} contains no executed tests", file=sys.stderr)
        return 1
    if failed or declared:
        print(
            f"FAIL: TRX {args.report} reports failures: {failed} result(s) not Passed/NotExecuted, "
            f"summary counters report {declared}",
            file=sys.stderr,
        )
        return 1
    if args.forbid_skipped and skipped > 0:
        print(
            f"FAIL: TRX {args.report} reports {skipped} skipped test(s); skips are forbidden here",
            file=sys.stderr,
        )
        return 1

    if args.expected_results is not None and len(results) != args.expected_results:
        summary_mismatch = True
    if summary_mismatch:
        print(f"FAIL: TRX {args.report} is incomplete: result counts differ from the summary", file=sys.stderr)
        return 1

    print(f"OK: {executed} test(s) executed, {skipped} skipped ({args.report})")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
