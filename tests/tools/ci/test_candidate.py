"""Verify that changing the release archive, source, or image references blocks CI."""

import hashlib
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / "scripts/ci"))
from candidate import IMAGES, PAYLOAD, REGISTRY, RUNTIME_IMAGES, validate_manifest


class CandidateManifestTests(unittest.TestCase):
    def test_manifest_binds_payload_revision_and_roles(self):
        source = "a" * 40
        image_digest = "sha256:" + "b" * 64
        with tempfile.TemporaryDirectory() as temporary:
            archive = Path(temporary) / PAYLOAD
            data = b"fixture"
            archive.write_bytes(data)
            images = {role: f"{REGISTRY}-{role}@{image_digest}" for role in IMAGES}
            manifest = {
                "version": 2, "commit": source, "images": images,
                "runtime_images": {
                    role: f"{tag.rsplit(':', 1)[0]}@{image_digest}" for role, tag in RUNTIME_IMAGES.items()
                },
                "compose": {"file": PAYLOAD, "digest": "sha256:" + hashlib.sha256(data).hexdigest()},
            }
            self.assertEqual(images, validate_manifest(manifest, source, REGISTRY, archive))
            with self.assertRaisesRegex(ValueError, "source commit"):
                validate_manifest(manifest, "c" * 40, REGISTRY, archive)
            archive.write_bytes(data + b" altered")
            with self.assertRaisesRegex(ValueError, "archive digest"):
                validate_manifest(manifest, source, REGISTRY, archive)
            archive.write_bytes(data)
            manifest["images"]["api"] = images["worker"]
            with self.assertRaisesRegex(ValueError, "digest reference for api"):
                validate_manifest(manifest, source, REGISTRY, archive)
