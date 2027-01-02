"""Verify that the shared command records a failed check and stops the run."""

import importlib.util
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[3]
spec = importlib.util.spec_from_file_location("packcall_checks", ROOT / "scripts/ci/checks.py")
checks = importlib.util.module_from_spec(spec)
spec.loader.exec_module(checks)


class SharedChecksTests(unittest.TestCase):
    def test_failed_check_is_reported_and_stops_following_steps(self):
        sha = "a" * 40
        results = (
            subprocess.CompletedProcess("git", 0, stdout=sha),
            subprocess.CompletedProcess("git", 0, stdout=""),
            subprocess.CompletedProcess("check_utf8_sources", 1),
        )
        with tempfile.TemporaryDirectory() as temporary:
            output = Path(temporary) / "results"
            args = ["checks.py", "all", "--output", str(output)]
            with (
                patch.object(checks.sys, "argv", args),
                patch.object(checks.platform, "platform", return_value="test"),
                patch.object(checks.platform, "machine", return_value="test"),
                patch.object(checks.subprocess, "run", side_effect=results),
            ):
                self.assertEqual(1, checks.main())
            report = json.loads((output / "report.json").read_text(encoding="utf-8"))
        self.assertEqual("failed", report["status"])
        self.assertEqual(sha, report["commit"])
        self.assertEqual([0, 0, 1], [step["exit_code"] for step in report["commands"]])

    def test_image_verification_requires_a_digest(self):
        args = ["checks.py", "verify-images", "--image", "packcall-api:latest"]
        with patch.object(checks.sys, "argv", args), self.assertRaises(SystemExit) as failure:
            checks.main()
        self.assertEqual(2, failure.exception.code)

    def test_report_preserves_actual_junit_case_count(self):
        sha = "a" * 40
        with tempfile.TemporaryDirectory() as temporary:
            output = Path(temporary) / "results"

            def invoke(command, **kwargs):
                command = list(map(str, command))
                if command[:2] == ["git", "rev-parse"]:
                    return subprocess.CompletedProcess(command, 0, stdout=sha)
                if command[:2] == ["git", "status"]:
                    return subprocess.CompletedProcess(command, 0, stdout="")
                if "pytest" in command:
                    report = next(Path(value) for value in command if str(value).startswith("--junitxml="))
                    report = Path(str(report).split("=", 1)[1])
                    report.write_text(
                        '<testsuites><testsuite name="pytest" tests="3" failures="0" errors="0" skipped="0">'
                        '<testcase name="a" /><testcase name="b" /></testsuite></testsuites>', encoding="utf-8")
                return subprocess.CompletedProcess(command, 0, stdout="")

            with (
                patch.object(checks.sys, "argv", ["checks.py", "quick", "--output", str(output)]),
                patch.object(checks.subprocess, "run", side_effect=invoke),
            ):
                self.assertEqual(0, checks.main())
            report = json.loads((output / "report.json").read_text(encoding="utf-8"))
        self.assertEqual(2, report["test_results"]["junit_cases"])
