"""Offline checks for the JUnit executed/skipped counter."""

import pathlib
import subprocess
import sys
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[3]
SCRIPT = ROOT / "scripts" / "ci" / "check_junit.py"


def junit(tests, skipped=0, failures=0, errors=0):
    cases = "".join('<testcase name="t{i}" />' for i in range(tests + skipped))
    return (
        '<testsuites><testsuite name="pytest" tests="{tests}" failures="{failures}" '
        'errors="{errors}" skipped="{skipped}">{cases}</testsuite></testsuites>'
    ).format(tests=tests, failures=failures, errors=errors, skipped=skipped, cases=cases)


class CheckJunitTests(unittest.TestCase):
    def run_gate(self, *arguments):
        return subprocess.run(
            [sys.executable, str(SCRIPT), *arguments],
            capture_output=True,
            text=True,
            encoding="utf-8",
        )

    def run_on(self, content, *arguments):
        with tempfile.TemporaryDirectory() as directory:
            path = pathlib.Path(directory) / "report.xml"
            path.write_text(content, encoding="utf-8")
            return self.run_gate(*arguments, str(path))

    def test_executed_tests_pass(self):
        result = self.run_on(junit(2))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("OK: 2 test(s) executed, 0 skipped", result.stdout)

    def test_zero_tests_fail(self):
        result = self.run_on(junit(0))
        self.assertEqual(1, result.returncode)
        self.assertIn("executed no tests", result.stderr)

    def test_skips_fail_under_forbid_skipped(self):
        result = self.run_on(junit(1, skipped=2), "--forbid-skipped")
        self.assertEqual(1, result.returncode)
        self.assertIn("2 skipped test(s); skips are forbidden", result.stderr)

    def test_skips_pass_without_flag(self):
        result = self.run_on(junit(1, skipped=2))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("1 test(s) executed, 2 skipped", result.stdout)

    def test_missing_file_is_an_environment_error(self):
        result = self.run_gate(str(ROOT / "missing.xml"))
        self.assertEqual(2, result.returncode)
        self.assertIn("cannot read JUnit", result.stderr)

    def test_malformed_xml_is_an_environment_error(self):
        result = self.run_on("<testsuites><broken>")
        self.assertEqual(2, result.returncode)
        self.assertIn("cannot read JUnit", result.stderr)

    # #178 (3.1.6): ошибка в JUnit не должна проходить при успешной сводке.
    def test_error_in_testcase_fails_with_successful_summary(self):
        content = (
            '<testsuites><testsuite name="pytest" tests="2" failures="0" errors="0" skipped="0">'
            '<testcase name="ok" /><testcase name="bad"><error message="boom" /></testcase>'
            '</testsuite></testsuites>')
        result = self.run_on(content)
        self.assertEqual(1, result.returncode)
        self.assertIn("failure(s) or error(s)", result.stderr)

    def test_failure_in_testcase_fails_with_successful_summary(self):
        content = (
            '<testsuites><testsuite name="pytest" tests="2" failures="0" errors="0" skipped="0">'
            '<testcase name="ok" /><testcase name="bad"><failure message="boom" /></testcase>'
            '</testsuite></testsuites>')
        result = self.run_on(content)
        self.assertEqual(1, result.returncode)
        self.assertIn("failure(s) or error(s)", result.stderr)

    def test_summary_failures_attribute_fails_without_failure_elements(self):
        result = self.run_on(junit(2, failures=1))
        self.assertEqual(1, result.returncode)
        self.assertIn("failure(s) or error(s)", result.stderr)

    def test_missing_all_testcases_fails_with_successful_summary(self):
        result = self.run_on(junit(2).replace('<testcase name="t{i}" />', ""))
        self.assertEqual(1, result.returncode)
        self.assertIn("no testcase", result.stderr)

    def test_partial_testcases_fail_with_expected_count(self):
        content = junit(2).replace('<testcase name="t{i}" />', "", 1)
        result = self.run_on(content, "--expected-results", "2")
        self.assertEqual(1, result.returncode)
        self.assertIn("incomplete", result.stderr)

    def test_subtests_pass_with_expected_case_count(self):
        result = self.run_on(junit(1), "--expected-results", "1")
        self.assertEqual(0, result.returncode, result.stderr)
        result = self.run_on(junit(1).replace('tests="1"', 'tests="3"'), "--expected-results", "1")
        self.assertEqual(0, result.returncode, result.stderr)

    def test_nested_suites_are_counted_once(self):
        content = (
            '<testsuites><testsuite name="parent" tests="3" failures="0" errors="0" skipped="0">'
            '<testcase name="parent-case" /><testsuite name="child" tests="2" failures="0" errors="0" skipped="0">'
            '<testcase name="child-a" /><testcase name="child-b" /></testsuite></testsuite></testsuites>')
        result = self.run_on(content, "--expected-results", "3")
        self.assertEqual(0, result.returncode, result.stderr)


if __name__ == "__main__":
    unittest.main()
