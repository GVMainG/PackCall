#!/usr/bin/env python3
"""Publish or verify the immutable OCI bundle for the checked-out PackCall commit."""

import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys

from checks import IMAGES, ROOT, SOURCE_LABEL


REGISTRY = "ghcr.io/gvmaing/packcall"
DIGEST = re.compile(r"sha256:[0-9a-f]{64}")
REPOSITORY = re.compile(r"[a-z0-9][a-z0-9.:-]*/[a-z0-9][a-z0-9._/-]*")
ARTIFACT_TYPE = "application/vnd.packcall.candidate.v1"
PAYLOAD = "packcall-compose.zip"
MANIFEST = "manifest.json"
REFERENCE = "reference.txt"
RUNTIME_IMAGES = {
    "postgres": "docker.io/library/postgres:18.6-alpine3.24",
    "caddy": "docker.io/library/caddy:2.10.2-alpine",
    "telegram": "docker.io/library/python:3.12.16-alpine3.24",
}
PAYLOAD_FILES = (
    "docker-compose.prod.yml", "docker-compose.test.yml", "docker-compose.env",
    "docker-compose.prod-unisender-go.yml", "config/appsettings.packcall.json",
    "src/PackCall.Ui", "tests/Emulators/Telegram/emulator.py",
)


def command(*args, cwd=ROOT, capture=False):
    return subprocess.run(
        list(map(str, args)), cwd=cwd, check=True, capture_output=capture,
        encoding="utf-8", errors="replace",
    ).stdout


def descriptor(reference, plain_http=False, allow_missing=False):
    args = ["oras", "manifest", "fetch", "--descriptor", reference]
    if plain_http:
        args.append("--plain-http")
    result = subprocess.run(args, cwd=ROOT, capture_output=True, encoding="utf-8")
    if result.returncode:
        # An absent tag can be created. Authentication and transport errors must stop publication.
        if allow_missing and re.search(r"MANIFEST_UNKNOWN|NAME_UNKNOWN|:\s*not found\s*$", result.stderr, re.I):
            return None
        raise ValueError(f"{reference}: {result.stderr.strip()}")
    digest = json.loads(result.stdout)["digest"]
    if not DIGEST.fullmatch(digest):
        raise ValueError(f"{reference}: invalid OCI digest")
    return digest


def sha256(path):
    with path.open("rb") as source:
        return "sha256:" + hashlib.file_digest(source, "sha256").hexdigest()


def validate_manifest(manifest, commit, registry, payload):
    if manifest["version"] != 2 or manifest["commit"] != commit:
        raise ValueError("Bundle version or source commit differs from the checkout")
    if manifest["compose"] != {"file": PAYLOAD, "digest": sha256(payload)}:
        raise ValueError("Compose archive digest differs from the manifest")
    images = manifest["images"]
    if set(images) != set(IMAGES):
        raise ValueError("The manifest must contain exactly the required image roles")
    for role, reference in images.items():
        repository, separator, digest = reference.partition("@")
        if repository != f"{registry}-{role}" or not separator or not DIGEST.fullmatch(digest):
            raise ValueError(f"Invalid digest reference for {role}")
    runtime = manifest["runtime_images"]
    if set(runtime) != set(RUNTIME_IMAGES):
        raise ValueError("The manifest must contain exactly the required infrastructure images")
    for role, tag in RUNTIME_IMAGES.items():
        repository, separator, digest = runtime[role].partition("@")
        if repository != tag.rsplit(":", 1)[0] or not separator or not DIGEST.fullmatch(digest):
            raise ValueError(f"Invalid infrastructure image for {role}")
    return images


def image_revision(reference, commit):
    template = '{{index .Config.Labels "' + SOURCE_LABEL + '"}}'
    if command("docker", "image", "inspect", "--format", template, reference, capture=True).strip() != commit:
        raise ValueError(f"{reference}: unexpected source revision")


def publish(args, commit, tag, repository):
    previous = descriptor(tag, args.plain_http, allow_missing=True)
    if previous:
        return f"{repository}@{previous}"

    images = {}
    missing = []
    scans = args.output / "scans"
    scans.mkdir()
    for role in IMAGES:
        image_tag = f"{args.registry}-{role}:sha-{commit}"
        digest = descriptor(image_tag, args.plain_http, allow_missing=True)
        if digest:
            images[role] = f"{args.registry}-{role}@{digest}"
            command("docker", "pull", images[role])
            image_revision(images[role], commit)
        else:
            missing.append(role)

    if missing:
        roles = [part for role in missing for part in ("--role", role)]
        command(sys.executable, ROOT / "scripts/ci/checks.py", "images", "--output", args.output / "build", *roles)

    for role in IMAGES:
        source = images[role] if role in images else f"packcall-ci-{role}:{commit}"
        command("trivy", "image", "--image-src", "docker", "--scanners", "vuln",
                "--severity", "HIGH,CRITICAL", "--ignore-unfixed", "--exit-code", "1",
                "--format", "json", "--output", scans / f"{role}.json", source)

    for role in missing:
        image_repository = f"{args.registry}-{role}"
        image_tag = f"{image_repository}:sha-{commit}"
        command("docker", "tag", f"packcall-ci-{role}:{commit}", image_tag)
        command("docker", "push", image_tag)
        images[role] = f"{image_repository}@{descriptor(image_tag, args.plain_http)}"

    archive = args.output / PAYLOAD
    command("git", "archive", "--format=zip", f"--output={archive}", commit, *PAYLOAD_FILES)
    runtime = {role: f"{tag.rsplit(':', 1)[0]}@{descriptor(tag)}" for role, tag in RUNTIME_IMAGES.items()}
    manifest = {"version": 2, "commit": commit, "images": images, "runtime_images": runtime,
                "compose": {"file": PAYLOAD, "digest": sha256(archive)}}
    (args.output / MANIFEST).write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    transfer = ("--plain-http",) if args.plain_http else ()
    command("oras", "push", "--artifact-type", ARTIFACT_TYPE, *transfer, tag,
            f"{MANIFEST}:application/json", f"{PAYLOAD}:application/zip", cwd=args.output)
    return f"{repository}@{descriptor(tag, args.plain_http)}"


def verify(args, commit, tag, repository):
    reference = f"{repository}@{descriptor(tag, args.plain_http)}"
    if args.expected and args.expected.read_text(encoding="utf-8").strip() != reference:
        raise ValueError("Bundle digest differs from the approved test result")
    transfer = ("--plain-http",) if args.plain_http else ()
    command("oras", "pull", *transfer, reference, cwd=args.output)
    manifest = json.loads((args.output / MANIFEST).read_text(encoding="utf-8"))
    images = validate_manifest(manifest, commit, args.registry, args.output / PAYLOAD)
    for role, image in images.items():
        digest = descriptor(f"{args.registry}-{role}:sha-{commit}", args.plain_http)
        if image != f"{args.registry}-{role}@{digest}":
            raise ValueError(f"Registry digest changed for {role}")
    refs = [part for image in images.values() for part in ("--image", image)]
    command(sys.executable, ROOT / "scripts/ci/checks.py", "verify-images",
            "--output", args.output / "images", *refs)
    return reference


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("publish", "verify"))
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--expected", type=Path, help="reference.txt from successful test verification")
    parser.add_argument("--registry", default=REGISTRY)
    parser.add_argument("--plain-http", action="store_true", help="allow HTTP only for a loopback test registry")
    args = parser.parse_args()
    if not REPOSITORY.fullmatch(args.registry):
        parser.error("registry must include a repository prefix")
    if args.plain_http and not args.registry.startswith("127.0.0.1:"):
        parser.error("--plain-http requires a loopback registry")
    if args.expected and args.mode != "verify":
        parser.error("--expected requires verify mode")
    args.output = args.output.resolve()
    try:
        if command("git", "status", "--porcelain", capture=True).strip():
            raise ValueError("Candidate processing requires a clean checkout")
        commit = command("git", "rev-parse", "HEAD", capture=True).strip()
        args.output.mkdir(parents=True)
        repository = f"{args.registry}-candidate"
        tag = f"{repository}:sha-{commit}"
        operation = publish if args.mode == "publish" else verify
        reference = operation(args, commit, tag, repository)
        (args.output / REFERENCE).write_text(reference + "\n", encoding="utf-8")
        print(reference)
        return 0
    except (OSError, ValueError, KeyError, TypeError, subprocess.CalledProcessError) as error:
        print(f"Candidate {args.mode} failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
