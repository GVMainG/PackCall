import sys
from pathlib import Path as _Path
_PERFORMANCE = _Path(__file__).resolve().parents[3] / "scripts/performance"
sys.path.insert(0, str(_PERFORMANCE))
import csv
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from analyze import analyze
from contract import ROOT,ContractError


class OfflineTests(unittest.TestCase):
    def create_session(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = root = Path(temporary.name)
        manifest = json.loads((ROOT / "examples/manifest.json").read_text())
        record = json.loads((ROOT / "examples/interval.json").read_text())
        record.update(start_utc="2026-10-31T17:00:05Z", end_utc="2026-10-31T17:00:15Z",
                      elapsed_start_s=5, elapsed_end_s=15)
        record["metrics"]["terminal.sent.cumulative"] = {
            **record["metrics"]["terminal.sent.delta"], "kind": "cumulative",
        }
        directory = root / "processes" / record["instance_id"]
        directory.mkdir(parents=True)
        clock = {"worker0": {"offset_s": 0.1, "uncertainty_s": 0.1}}
        files = {
            root / "manifest.json": manifest,
            root / "processing-epoch.json": {"request_start_utc": record["start_utc"]},
            root / "initial.json": {"sent": 0, "failed": 0},
            root / "final.json": {"sent": 3, "failed": 0},
            directory / "process.json": {"instance_id": record["instance_id"]},
            directory / "stopped.json": {"telemetry_status": "complete"},
            root / "clock-initial.json": clock,
            root / "clock-final.json": {"schema_version": 1, **clock},
        }
        for path, value in files.items():
            path.write_text(json.dumps(value))
        self.interval = directory / "intervals-000000.jsonl"
        self.interval.write_text(json.dumps(record) + "\n")

    def snapshot(self):
        return {path: path.read_bytes() for path in self.root.rglob("*") if path.is_file()}

    def test_repeatable_without_network_and_source_is_immutable(self):
        self.create_session()
        before = self.snapshot()
        with patch("socket.create_connection", side_effect=AssertionError("network_forbidden")):
            first = analyze(self.root)
            first_bytes = (self.root / "summary.json").read_bytes()
            second = analyze(self.root)
        self.assertEqual(0, first["reconciliation_difference"])
        self.assertEqual(0, first["cumulative_reconciliation_difference"])
        self.assertEqual("verified", first["clock_quality"])
        self.assertEqual(first, second)
        self.assertEqual(first_bytes, (self.root / "summary.json").read_bytes())
        self.assertTrue((self.root / "charts/volume.svg").exists())
        for path, original in before.items():
            self.assertEqual(original, path.read_bytes())
        record = json.loads(self.interval.read_text())
        record["schema_version"] = 2
        self.interval.write_text(json.dumps(record) + "\n")
        with self.assertRaises(ContractError):
            analyze(self.root)

    def test_missing_epoch_uses_manifest_start(self):
        self.create_session()

        def first_start():
            analyze(self.root)
            with (self.root / "series.csv").open(newline="") as series:
                return float(next(csv.DictReader(series))["start_s"])

        self.assertEqual(0, first_start())
        (self.root / "processing-epoch.json").unlink()
        self.assertEqual(5, first_start())

    def test_missing_snapshot_leaves_both_reconciliations_unknown(self):
        for name in ("initial.json", "final.json"):
            with self.subTest(name=name):
                self.create_session()
                (self.root / name).unlink()
                result = analyze(self.root)
                self.assertIsNone(result["db_terminal_delta"])
                self.assertIsNone(result["reconciliation_difference"])
                self.assertIsNone(result["cumulative_reconciliation_difference"])

    def assert_first_json_error(self, document):
        before = self.snapshot()
        with self.assertRaises(json.JSONDecodeError) as expected:
            json.loads(document)
        with self.assertRaises(json.JSONDecodeError) as actual:
            analyze(self.root)
        self.assertEqual(str(expected.exception), str(actual.exception))
        self.assertEqual(before, self.snapshot())

    def test_corrupt_json_reports_first_error_before_writing(self):
        names = ("processing-epoch.json", "final.json", "initial.json")
        for i, first in enumerate(names):
            for second in (None, *names[i+1:]):
                with self.subTest(first=first, second=second):
                    self.create_session()
                    (self.root / first).write_text("{")
                    if second:
                        (self.root / second).write_text("[")
                    self.assert_first_json_error("{")

    def test_corrupt_clock_probe_is_read_only_with_its_pair(self):
        names = ("clock-initial.json", "clock-final.json")
        for damaged, other in (names, names[::-1]):
            with self.subTest(damaged=damaged):
                self.create_session()
                path = self.root / damaged
                path.write_text("{")
                self.assert_first_json_error("{")
                (self.root / other).unlink()

                original_read = Path.read_text

                def read_without_probe(source, *args, **kwargs):
                    self.assertNotEqual(path, source, "Одиночную пробу часов прочитали")
                    return original_read(source, *args, **kwargs)

                with patch.object(Path, "read_text", read_without_probe):
                    self.assertEqual("unknown", analyze(self.root)["clock_quality"])


if __name__=="__main__":unittest.main()
