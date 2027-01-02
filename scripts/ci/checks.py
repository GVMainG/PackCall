#!/usr/bin/env python3
"""Run PackCall checks locally or in CI and write the result to report.json."""

import argparse
from datetime import datetime, timezone
import json
from pathlib import Path
import platform
import re
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
IMAGES = {
    "api": ("src/PackCall.Api/Dockerfile", "."),
    "worker": ("src/PackCall.Worker/Dockerfile", "."),
    "migrator": ("src/PackCall.Migrator/Dockerfile", "."),
    "email-emulator": ("tests/Emulators/Email/Dockerfile", "tests/Emulators/Email"),
}
IMAGE_REFERENCE = re.compile(r"[a-z0-9][a-z0-9._:/-]*@sha256:[a-f0-9]{64}")
SOURCE_LABEL = "org.opencontainers.image.revision"
PYTHON = sys.executable


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "mode", choices=("all", "quick", "build", "test", "images", "verify-images"),
        nargs="?", default="all",
    )
    parser.add_argument("--output", type=Path, help="new directory for the reports")
    parser.add_argument("--image", action="append", default=[], help="image reference with a digest")
    parser.add_argument("--role", action="append", choices=IMAGES, help="image to build in images mode")
    parser.add_argument("--audit", action="store_true", help="fail on high or critical NuGet findings")
    args = parser.parse_args()
    if (args.mode == "verify-images") != bool(args.image):
        parser.error("verify-images requires --image, which is only valid for verify-images")
    if any(not IMAGE_REFERENCE.fullmatch(image) for image in args.image):
        parser.error("expected image reference ending in @sha256:<64 lowercase hex characters>")
    if args.role and args.mode != "images":
        parser.error("--role requires images mode")
    if args.audit and args.mode not in ("all", "build"):
        parser.error("--audit requires all or build mode")
    if args.output:
        output = args.output.resolve()
        output.mkdir(parents=True)
    else:
        parent = ROOT / "artifacts/ci"
        parent.mkdir(parents=True, exist_ok=True)
        output = Path(tempfile.mkdtemp(prefix=f"{args.mode}-", dir=parent))
    print(f"Reports: {output}", flush=True)

    start = time.monotonic()
    report = {
        "mode": args.mode,
        "started_at": datetime.now(timezone.utc).isoformat(),
        "commit": None,
        "dirty": None,
        "environment": {"os": platform.platform(), "arch": platform.machine(), "python": platform.python_version()},
        "commands": [],
        "images": {},
        "test_results": {},
        "status": "failed",
    }

    def run(*command, capture=False):
        command = list(map(str, command))
        record = {"argv": command, "exit_code": None}
        report["commands"].append(record)
        before = time.monotonic()
        try:
            result = subprocess.run(
                command, cwd=ROOT, check=False, stdout=subprocess.PIPE if capture else None,
                encoding="utf-8", errors="replace",
            )
            record["exit_code"] = result.returncode
            result.check_returncode()
            return result.stdout.strip() if capture else None
        finally:
            record["duration_seconds"] = round(time.monotonic() - before, 3)

    try:
        report["commit"] = run("git", "rev-parse", "HEAD", capture=True)
        report["dirty"] = bool(run("git", "status", "--porcelain", capture=True))
        if args.mode in ("all", "quick"):
            junit = output / "python.xml"
            run(PYTHON, "scripts/ci/check_utf8_sources.py")
            run(PYTHON, "-m", "pytest", "tests/tools/ci", "tests/tools/performance",
                "tests/tools/operators", "-q", f"--junitxml={junit}")
            run(PYTHON, "scripts/ci/check_junit.py", "--forbid-skipped", junit)
            report["test_results"]["junit_cases"] = len(ET.parse(junit).getroot().findall(".//testcase"))
        if args.mode in ("all", "build"):
            report["environment"]["dotnet_sdk"] = run("dotnet", "--version", capture=True)
            audit = ("-p:NuGetAudit=true", "-p:NuGetAuditMode=all",
                     "-warnaserror:NU1900,NU1903,NU1904,NU1905") if args.audit else ()
            run("dotnet", "build", "PackCall.slnx", "-c", "Release", *audit)
        if args.mode in ("all", "test", "images", "verify-images"):
            report["environment"]["docker_engine"] = run(
                "docker", "version", "--format", "{{.Server.Version}}", capture=True,
            )
        if args.mode in ("all", "test"):
            run(PYTHON, "scripts/performance/postgres_tests.py", "--output", output / "postgres")
            trx = output / "postgres" / "full.trx"
            report["test_results"]["trx_results"] = len(ET.parse(trx).getroot().findall(".//{*}UnitTestResult"))
        if args.mode in ("all", "images"):
            for name in dict.fromkeys(args.role or IMAGES):
                dockerfile, context = IMAGES[name]
                image = f"packcall-ci-{name}:{report['commit']}"
                run("docker", "build", "--pull", "-f", dockerfile, "-t", image, "--label",
                    f"{SOURCE_LABEL}={report['commit']}", context)
                image_id = run("docker", "image", "inspect", "--format", "{{.Id}}", image, capture=True)
                report["images"][name] = {"reference": image, "id": image_id}
        if args.mode == "verify-images":
            for image in args.image:
                run("docker", "pull", image)
                label_format = '{{index .Config.Labels "' + SOURCE_LABEL + '"}}'
                revision = run("docker", "image", "inspect", "--format", label_format, image, capture=True)
                if revision != report["commit"]:
                    raise ValueError(f"{image}: revision label differs from HEAD")
                report["images"][image] = {"digest": image.split("@")[1], "revision": revision}
        report["status"] = "passed"
        return 0
    except (OSError, ValueError, ET.ParseError, subprocess.CalledProcessError) as error:
        print(f"Check failed: {error}", file=sys.stderr)
        return 1
    finally:
        report["duration_seconds"] = round(time.monotonic() - start, 3)
        (output / "report.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    sys.exit(main())
