#!/usr/bin/env python3
"""Verify a published PackCall candidate in a fresh Docker Compose project."""

import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path, PurePosixPath
import platform
import re
import secrets
import signal
import subprocess
import sys
import time
from urllib.error import URLError
from urllib.request import ProxyHandler, Request, build_opener
from uuid import UUID, uuid4
from zipfile import ZipFile

from candidate import MANIFEST, PAYLOAD, PAYLOAD_FILES, REGISTRY, validate_manifest
from checks import ROOT


SERVICES = {
    "api": "packcall.api", "worker": "packcall.worker", "migrator": "packcall.migrator",
    "email-emulator": "packcall.test-email-operator", "postgres": "packcall.db",
    "telegram": "packcall.test-telegram", "caddy": "packcall.ui",
}
PROJECT = re.compile(r"packcall-ci-[a-f0-9]{12}")
COMPOSE = "stand.compose.json"
PREFIXES = ("POSTGRES_", "PACKCALL_", "UNISENDER_", "TELEGRAM_", "TEST_", "OPERATORS__",
            "CONNECTIONSTRINGS__", "COMPOSE_", "DOCKER_REGISTRY")
LOOPBACK = build_opener(ProxyHandler({}))


def command(*args, env=None, data=None, timeout=60):
    return subprocess.run(
        list(map(str, args)), cwd=ROOT, env=env, input=data, capture_output=True,
        encoding="utf-8", errors="replace", timeout=timeout, check=True,
    ).stdout.strip()


def compose_args(work, project):
    return ("docker", "compose", "--env-file", work / "stand.env", "-p", project, "-f", work / COMPOSE)


def load_config(work):
    config = json.loads((work / COMPOSE).read_text(encoding="utf-8"))
    name = config["name"]
    if not PROJECT.fullmatch(name) or set(config["services"]) != set(SERVICES.values()):
        raise ValueError("Unexpected Compose project or services")
    for collection in ("volumes", "networks"):
        if any(item.get("external") or not item["name"].startswith(f"{name}_")
               for item in config[collection].values()):
            raise ValueError("Stand resources must belong to its own Compose project")
    return config


def cleanup(work):
    if not (work / COMPOSE).exists():
        return
    config = load_config(work)
    command(*compose_args(work, config["name"]), "down", "--volumes", "--remove-orphans", timeout=90)
    label = "label=com.docker.compose.project=" + config["name"]
    for kind in ("container", "network", "volume"):
        options = ("--all",) if kind == "container" else ()
        if command("docker", kind, "ls", *options, "--filter", label, "--quiet"):
            raise ValueError(f"{kind} resources remain in the test project")


def checkout_bundle(bundle, destination):
    with ZipFile(bundle / PAYLOAD) as archive:
        for item in archive.infolist():
            path = PurePosixPath(item.filename)
            if (path.is_absolute() or ".." in path.parts or "\\" in item.filename
                    or not any(path == PurePosixPath(entry) or PurePosixPath(entry) in path.parents
                               or (item.is_dir() and path in PurePosixPath(entry).parents)
                               for entry in PAYLOAD_FILES)):
                raise ValueError("Unexpected member in the Compose archive")
        archive.extractall(destination)


def create_config(work, bundle, images, password, project):
    payload = work / "payload"
    checkout_bundle(bundle, payload)
    settings = work / "stand.env"
    settings.write_text(
        f"POSTGRES_PASSWORD={password}\nPACKCALL_API_PORT=0\nPACKCALL_UI_PORT=0\n",
        encoding="utf-8",
    )
    env = {key: value for key, value in os.environ.items() if not key.upper().startswith(PREFIXES)}
    config = json.loads(command(
        "docker", "compose", "--env-file", settings, "-p", project, "-f",
        payload / "docker-compose.test.yml", "config", "--format", "json", env=env,
    ))
    if set(config["services"]) != set(SERVICES.values()):
        raise ValueError("Unexpected services in the test Compose file")
    for role, name in SERVICES.items():
        service = config["services"][name]
        service.pop("build", None)
        service["image"] = images[role]
    worker = config["services"]["packcall.worker"]
    env = worker["environment"]
    if (set(worker["networks"]) != {"default"} or not config["networks"]["default"]["internal"]
            or env["PACKCALL_ENVIRONMENT"] != "test"
            or env["TELEGRAM_API_BASE_URL"] != "http://packcall.test-telegram:8000"
            or env["Operators__email__EmailMockAgnosticHttp__Url"] != "http://packcall.test-email-operator:8000"
            or any(key.startswith("UNISENDER_") or "TOKEN" in key for key in env)):
        raise ValueError("The Worker must use the isolated test network and local emulators")
    env["DeliveryWorker__LockDuration"] = "00:00:15"
    env["DeliveryWorker__RecoveryInterval"] = "00:00:01"
    (work / COMPOSE).write_text(json.dumps(config), encoding="utf-8")
    load_config(work)


def http(url, body=None, raw=False):
    payload = json.dumps(body).encode() if body is not None else None
    request = Request(url, payload, {"Content-Type": "application/json"})
    with LOOPBACK.open(request, timeout=10) as response:
        return response.read() if raw else json.load(response)


def wait_for(call, description, timeout=45):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            value = call()
            if value:
                return value
        except (URLError, ConnectionError, TimeoutError):
            pass
        time.sleep(0.2)
    raise ValueError(f"Timed out: {description}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("run", "cleanup"))
    parser.add_argument("--work", type=Path, required=True)
    parser.add_argument("--bundle", type=Path)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--stage", choices=("test", "master"), default="test")
    parser.add_argument("--load-count", type=int)
    parser.add_argument("--registry", default=REGISTRY)
    args = parser.parse_args()
    work = args.work.resolve()
    if args.mode == "cleanup":
        cleanup(work)
        return 0
    if args.bundle is None or args.output is None:
        parser.error("run requires --bundle and --output")
    args.output.mkdir(parents=True)
    work.mkdir(parents=True, mode=0o700)
    bundle = args.bundle.resolve()
    project = "packcall-ci-" + uuid4().hex[:12]
    started = time.monotonic()
    password = secrets.token_urlsafe(24)
    report = {
        "status": "failed", "project": project, "stage": args.stage,
        "started_at": datetime.now(timezone.utc).isoformat(),
        "environment": {"os": platform.platform(), "arch": platform.machine(), "cpus": os.cpu_count()},
        "checks": {},
    }

    def compose(*parts, **options):
        return command(*compose_args(work, project), *parts, **options)

    def sql(query, *options):
        return compose("exec", "-T", "packcall.db", "psql", "-X", "-U", "packcall", "-d", "packcall",
                       "-At", "-v", "ON_ERROR_STOP=1", *options, data=query)

    def endpoint(service, port):
        address = compose("port", service, port)
        if not re.fullmatch(r"127\.0\.0\.1:[1-9][0-9]{0,4}", address):
            raise ValueError("The stand must expose ports only on loopback")
        return "http://" + address

    def interrupted(signum, frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, interrupted)
    try:
        commit = command("git", "rev-parse", "HEAD")
        manifest = json.loads((bundle / MANIFEST).read_text(encoding="utf-8"))
        images = validate_manifest(manifest, commit, args.registry, bundle / PAYLOAD) | manifest["runtime_images"]
        report["commit"] = commit
        report["images"] = images
        report["bundle"] = (bundle / "reference.txt").read_text(encoding="utf-8").strip()
        report["environment"]["docker"] = command("docker", "version", "--format", "{{.Server.Version}}")
        report["environment"]["compose"] = command("docker", "compose", "version", "--short")
        report["environment"]["docker_memory_bytes"] = int(command("docker", "info", "--format", "{{.MemTotal}}"))
        trailer = command("git", "log", "-1", "--format=%(trailers:key=PackCall-Load-Count,valueonly)")
        load_count = args.load_count if args.load_count is not None else int(trailer or 0)
        if args.stage == "master" and load_count == 0:
            load_count = 10000
        if not 0 <= load_count <= 100000:
            raise ValueError("PackCall-Load-Count must be in the range from 0 to 100000")
        create_config(work, bundle, images, password, project)
        compose("pull", timeout=300)
        compose("up", "-d", "--no-build", "--pull", "never", timeout=180)
        api = endpoint("packcall.api", "8080") + "/api/"
        ui = endpoint("packcall.ui", "80")
        wait_for(lambda: http(api + "channels") == ["email", "telegram"], "API readiness")
        wait_for(lambda: b"PackCall" in http(ui + "/", raw=True), "UI readiness")
        if sql("SELECT environment FROM packcall_environment;") != "test":
            raise ValueError("Migrator did not mark the database as test")
        report["checks"]["migration_and_ui"] = "passed"

        if load_count:
            seed = (ROOT / "scripts/performance/sql/seed.sql").read_text(encoding="utf-8")
            sql(seed, "-v", f"count={load_count}")
            campaign = http(api + "campaigns", {
                "name": "CI load", "messageText": "Synthetic load", "selection": "all",
                "channels": ["email"], "operators": [{"channel": "email", "name": "EmailMockAgnosticHttp"}],
            })
            cid = str(UUID(campaign["id"]))
            before = time.monotonic()
            http(api + f"campaigns/{cid}/start", {})
            wait_for(lambda: http(api + f"campaigns/{cid}")["campaign"]["status"] == "Completed",
                     "load campaign", timeout=480)
            sent = int(sql(f"SELECT count(*) FROM deliveries WHERE campaign_id = '{cid}' AND delivery_status = 2;"))
            if sent != load_count:
                raise ValueError("Load campaign delivery count differs from the profile")
            elapsed = time.monotonic() - before
            report["load"] = {"deliveries": sent, "seconds": round(elapsed, 3),
                              "deliveries_per_hour": round(sent * 3600 / elapsed)}
        else:
            report["load"] = {"deliveries": 0}

        report["checks"]["mixed_campaign"] = command(
            sys.executable, ROOT / "tests/acceptance/telegram/mixed.py", project,
            "--compose-file", work / COMPOSE, "--smoke", timeout=60,
            env=os.environ | {"NO_PROXY": "127.0.0.1,localhost", "no_proxy": "127.0.0.1,localhost"},
        )
        probe = (
            "import socket\n"
            "try: conn = socket.create_connection(('1.1.1.1',443),timeout=2)\n"
            "except OSError: pass\n"
            "else: conn.close(); raise SystemExit('external connection allowed')"
        )
        compose("exec", "-T", "packcall.test-email-operator", "python", "-c", probe, timeout=10)
        report["checks"]["operator_egress_denied"] = "passed"

        contact = http(api + "contacts", {"channels": [{"channel": "telegram", "address": "900006"}]})
        campaign = http(api + "campaigns", {
            "name": "CI recovery", "messageText": "Synthetic recovery", "selection": "contactIds",
            "contactIds": [contact["id"]], "channels": ["telegram"],
            "operators": [{"channel": "telegram", "name": "telegram-bot"}],
        })
        cid = str(UUID(campaign["id"]))
        http(api + f"campaigns/{cid}/start", {})
        wait_for(lambda: "TelegramRecoveryProbeStarted" in compose(
            "logs", "--no-color", "packcall.test-telegram"
        ), "Telegram emulator received the first recovery request")
        worker = wait_for(lambda: sql(
            f"SELECT worker_id FROM deliveries WHERE campaign_id = '{cid}' AND delivery_status = 1 AND attempt_count = 1;"
        ), "Worker owns the started attempt")
        compose("kill", "-s", "SIGKILL", "packcall.worker")
        compose("up", "-d", "--no-deps", "--no-build", "--pull", "never", "packcall.worker")
        wait_for(lambda: http(api + f"campaigns/{cid}")["campaign"]["status"] == "Completed",
                 "Worker recovered the campaign", timeout=75)
        terminal = sql(
            f"SELECT j.worker_id FROM delivery_status_journal j JOIN deliveries d ON d.id = j.delivery_id "
            f"WHERE d.campaign_id = '{cid}' AND j.new_status = 2;"
        ).splitlines()
        if len(terminal) != 1 or not terminal[0] or terminal[0] == worker:
            raise ValueError("Expected one terminal event from the replacement Worker")
        report["checks"]["worker_recovery"] = "passed"
        report["status"] = "passed"
    except (OSError, KeyError, ValueError, TypeError, subprocess.SubprocessError, KeyboardInterrupt) as error:
        details = getattr(error, "stderr", None) or str(error)
        print(f"Stand failed: {str(details).replace(password, '[redacted]')[-2000:]}", file=sys.stderr)
        if (work / COMPOSE).exists():
            try:
                details = compose("logs", "--no-color", "--tail", "40", timeout=15)
                (args.output / "diagnostics.log").write_text(details.replace(password, "[redacted]"), encoding="utf-8")
            except (OSError, subprocess.SubprocessError):
                pass
    finally:
        try:
            cleanup(work)
            report["cleanup"] = "passed"
        except (OSError, KeyError, ValueError, subprocess.SubprocessError) as error:
            report["cleanup"] = "failed"
            report["status"] = "failed"
            print(f"Stand cleanup failed: {error}", file=sys.stderr)
        report["duration_seconds"] = round(time.monotonic() - started, 3)
        (args.output / "report.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    return 0 if report["status"] == "passed" else 1


if __name__ == "__main__":
    sys.exit(main())
