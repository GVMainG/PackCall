"""Verify that the stand cannot remove resources outside its Compose project."""

import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / "scripts/ci"))
from stand import COMPOSE, SERVICES, load_config


class StandCleanupTests(unittest.TestCase):
    def test_only_project_owned_volumes_and_networks(self):
        project = "packcall-ci-123456abcdef"
        config = {
            "name": project,
            "services": dict.fromkeys(SERVICES.values(), {}),
            "networks": {"default": {"name": project + "_default"}},
            "volumes": {"database": {"name": project + "_database"}},
        }
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary)
            (path / COMPOSE).write_text(json.dumps(config), encoding="utf-8")
            self.assertEqual(config, load_config(path))
            for volume in ({"name": "production_db"}, {"external": True, "name": project + "_database"}):
                with self.subTest(volume=volume):
                    config["volumes"]["database"] = volume
                    (path / COMPOSE).write_text(json.dumps(config), encoding="utf-8")
                    with self.assertRaisesRegex(ValueError, "Compose project"):
                        load_config(path)
