"""Verify promotion guards and repeatable packaging without changing Git refs."""

import hashlib
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / "scripts/ci"))
from candidate import IMAGES, RUNTIME_IMAGES, REGISTRY
import release
from release import check_transition, prepare, release_assets


class ReleaseTests(unittest.TestCase):
    def test_promotion_rejects_stale_test_and_wrong_parents(self):
        old, candidate, other = ("a" * 40, "b" * 40, "c" * 40)
        heads = {"refs/heads/master": old, "refs/heads/test": candidate}
        self.assertEqual(old, check_transition(heads, candidate, [old]))
        for parents in ([other], [old, other], []):
            with self.subTest(parents=parents), self.assertRaises(ValueError):
                check_transition(heads, candidate, parents)
        with self.assertRaisesRegex(ValueError, "no longer at test"):
            check_transition(heads, other, [old])
        with self.assertRaisesRegex(ValueError, "master"):
            check_transition(heads, candidate, [old], publish=True)

    def test_kit_is_stable_and_only_contains_production_services(self):
        sha = "a" * 40
        digest = "sha256:" + "b" * 64
        images = {role: f"{REGISTRY}-{role}@{digest}" for role in IMAGES}
        runtime = {role: f"{tag.rsplit(':', 1)[0]}@{digest}" for role, tag in RUNTIME_IMAGES.items()}
        prod = (
            "name: packcall-prod\n"
            "services:\n"
            "  packcall.api:\n"
            "    image: ${DOCKER_REGISTRY:-}packcallapi\n"
            "    build:\n"
            "      context: .\n"
            "      dockerfile: src/PackCall.Api/Dockerfile\n"
            "  packcall.worker:\n"
            "    image: ${DOCKER_REGISTRY:-}packcallworker\n"
            "    build:\n"
            "      context: .\n"
            "      dockerfile: src/PackCall.Worker/Dockerfile\n"
            "  packcall.migrator:\n"
            "    image: ${DOCKER_REGISTRY:-}packcallmigrator\n"
            "    build:\n"
            "      context: .\n"
            "      dockerfile: src/PackCall.Migrator/Dockerfile\n"
            "  packcall.db:\n"
            "    image: postgres:18.6-alpine3.24\n"
            "  packcall.ui:\n"
            "    image: caddy:2.10.2-alpine\n"
        )
        with tempfile.TemporaryDirectory() as temporary:
            bundle = Path(temporary)
            payload = bundle / "packcall-compose.zip"
            with ZipFile(payload, "w") as archive:
                for name in ("docker-compose.test.yml", "docker-compose.env",
                             "config/appsettings.packcall.json", "src/PackCall.Ui/index.html",
                             "tests/Emulators/Telegram/emulator.py"):
                    archive.writestr(name, "fixture")
                archive.writestr("docker-compose.prod.yml", prod)
            source = hashlib.sha256(payload.read_bytes()).hexdigest()
            manifest = {
                "version": 2, "commit": sha, "images": images, "runtime_images": runtime,
                "compose": {"file": payload.name, "digest": "sha256:" + source},
            }
            (bundle / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
            (bundle / "reference.txt").write_text(f"{REGISTRY}-candidate@{digest}\n", encoding="utf-8")
            first, _ = prepare(bundle, sha, "v0.0.0-rehearsal.1", bundle / "first")
            second, _ = prepare(bundle, sha, "v0.0.0-rehearsal.1", bundle / "second")
            self.assertEqual(first.read_bytes(), second.read_bytes())
            repeated, _ = prepare(bundle, sha, "v0.0.0-rehearsal.1", bundle / "first")
            self.assertEqual(first.read_bytes(), repeated.read_bytes())
            with ZipFile(first) as kit:
                self.assertNotIn("docker-compose.test.yml", kit.namelist())
                self.assertNotIn("docker-compose.prod.yml", kit.namelist())
                self.assertNotIn("compose.images.yaml", kit.namelist())
                compose = kit.read("docker-compose.yml").decode()
                self.assertIn("packcall.api:", compose)
                self.assertIn(images["migrator"], compose)
                self.assertIn(runtime["postgres"], compose)
                self.assertIn(runtime["caddy"], compose)
                self.assertNotIn(images["email-emulator"], compose)
                self.assertNotIn("build:", compose)

    def test_partial_draft_upload_resumes_without_replacing_assets(self):
        sha, tag = "a" * 40, "v1.0.0-rc.1"
        ref = f"refs/tags/{tag}"
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary)
            kit, checksum, notes = (path / name for name in ("packcall.zip", "SHA256SUMS", "notes.md"))
            kit.write_bytes(b"fixture")
            checksum.write_text("fixture", encoding="utf-8")
            notes.write_text("Утверждённые заметки.\n", encoding="utf-8")
            calls = []

            def invoke(*args, **kwargs):
                calls.append(args)
                if args[:2] == ("git", "ls-remote"):
                    return f"{'b' * 40}\t{ref}\n{sha}\t{ref}^{{}}"
                if args[:2] == ("git", "for-each-ref"):
                    return ""
                if args[:3] == ("gh", "release", "view"):
                    return json.dumps({"tagName": tag, "isPrerelease": True, "isDraft": True,
                                       "body": "Утверждённые заметки.\r\n", "assets": [{"name": kit.name}]})
                if args[:3] == ("gh", "release", "download"):
                    (Path(args[-1]) / kit.name).write_bytes(kit.read_bytes())
                return ""

            with patch.object(release, "command", side_effect=invoke):
                release_assets(tag, sha, notes, (kit, checksum), apply=True)
            self.assertEqual(calls[-2][:3], ("gh", "release", "upload"))
            self.assertIn(checksum, calls[-2])
            self.assertNotIn(kit, calls[-2])
            self.assertEqual(calls[-1][:3], ("gh", "release", "edit"))
            self.assertIn("--draft=false", calls[-1])
