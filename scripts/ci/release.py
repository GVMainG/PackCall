#!/usr/bin/env python3
"""Prepare a release kit and let the owner promote and publish the verified SHA."""

import argparse
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo

import yaml

from candidate import MANIFEST, PAYLOAD, REGISTRY, REFERENCE, sha256, validate_manifest
from checks import IMAGES, ROOT
from stand import SERVICES, checkout_bundle


REPO = "GVMainG/PackCall"
OWNER = "118634035"
SHA = re.compile(r"[a-f0-9]{40}")
VERSION = re.compile(r"v(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?")
PRODUCTION = ("api", "worker", "migrator", "postgres", "caddy")
REQUIRED_JOBS = {"Проверки исходников", "Сверить комплект по digest", "Изолированный Runner"}
COMPOSE_ARGS = "docker compose --env-file .env -f docker-compose.yml"


def command(*args, missing=False):
    result = subprocess.run(
        list(map(str, args)), cwd=ROOT, capture_output=True, encoding="utf-8", errors="replace", timeout=120,
    )
    if result.returncode:
        if missing and result.stderr.strip().lower() in {"release not found", "gh: not found (http 404)"}:
            return None
        raise ValueError(f"{args[0]} {args[1]}: {result.stderr.strip()[-1000:]}")
    return result.stdout.strip()


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8"))


def branch_heads():
    return dict(line.split()[::-1] for line in command(
        "git", "ls-remote", "--heads", "origin", "refs/heads/test", "refs/heads/master",
    ).splitlines())


def check_origin():
    allowed = {
        f"https://github.com/{REPO}", f"https://github.com/{REPO}.git",
        f"git@github.com:{REPO}.git", f"ssh://git@github.com/{REPO}.git",
    }
    for options in ((), ("--push",)):
        urls = command("git", "remote", "get-url", *options, "--all", "origin").splitlines()
        if not urls or any(url not in allowed for url in urls):
            raise ValueError("Origin must point to the PackCall GitHub repository")


def check_transition(heads, commit, parents, publish=False):
    if heads["refs/heads/test"] != commit:
        raise ValueError("The chosen commit is no longer at test")
    master = heads["refs/heads/master"]
    if master != commit and (publish or parents != [master]):
        raise ValueError("Expected the current master as the candidate's only parent")
    return master


def local_evidence(path, commit):
    report = read_json(path)
    if (report["mode"] != "all" or report["commit"] != commit or report["dirty"] is not False
            or report["status"] != "passed" or not report["commands"] or set(report["images"]) != set(IMAGES)
            or any(step["exit_code"] != 0 for step in report["commands"])):
        raise ValueError("A successful full local report from a clean checkout of this SHA is required")
    argvs = [" ".join(map(str, step.get("argv", []))) for step in report["commands"]]
    required = {
        "UTF-8 check": any("check_utf8_sources.py" in argv for argv in argvs),
        "Python tests": any(" -m pytest" in f" {argv}" for argv in argvs),
        "JUnit check": any("check_junit.py" in argv for argv in argvs),
        ".NET build": any(argv.startswith("dotnet build") for argv in argvs),
        ".NET tests": any("postgres_tests.py" in argv for argv in argvs),
        "image builds": sum(1 for argv in argvs if argv.startswith("docker build")) >= len(IMAGES),
    }
    missing = [name for name, present in required.items() if not present]
    if missing:
        raise ValueError("The local report is incomplete; missing: " + ", ".join(missing))
    try:
        junit_cases = report["test_results"]["junit_cases"]
        trx_results = report["test_results"]["trx_results"]
        if not isinstance(junit_cases, int) or not isinstance(trx_results, int) or junit_cases <= 0 or trx_results <= 0:
            raise ValueError
    except (KeyError, TypeError, ValueError):
        raise ValueError("The local report has no independent test result counts") from None
    command(sys.executable, ROOT / "scripts/ci/check_junit.py", "--forbid-skipped",
            "--expected-results", junit_cases, path.parent / "python.xml")
    command(sys.executable, ROOT / "scripts/ci/check_trx.py", "--forbid-skipped",
            "--expected-results", trx_results, path.parent / "postgres/full.trx")


def read_bundle(bundle, commit, registry=REGISTRY):
    manifest = read_json(bundle / MANIFEST)
    images = validate_manifest(manifest, commit, registry, bundle / PAYLOAD) | manifest["runtime_images"]
    return images, (bundle / REFERENCE).read_text(encoding="utf-8").strip()


def stand_evidence(report, image_refs, reference, commit, branch):
    checks = report["checks"]
    if (report["status"] != "passed" or report["cleanup"] != "passed" or report["commit"] != commit
            or report["stage"] != branch or report["images"] != image_refs or report["bundle"] != reference
            or any(checks.get(name) != "passed" for name in
                   ("migration_and_ui", "operator_egress_denied", "worker_recovery"))
            or not checks.get("mixed_campaign", "").startswith("PASS mixed_success:")
            or (branch == "master" and report["load"]["deliveries"] <= 0)):
        raise ValueError(f"Stale, incomplete or failed stand evidence for {branch}")


def github_evidence(branch, commit, storage):
    runs = json.loads(command(
        "gh", "run", "list", "--repo", REPO, "--workflow", "packcall.yml", "--branch", branch,
        "--commit", commit, "--event", "push", "--limit", "1",
        "--json", "databaseId,attempt,headSha,headBranch,status,conclusion,url",
    ))
    if not runs:
        raise ValueError(f"No GitHub run for {branch} and {commit}")
    run = runs[0]
    if (run["headSha"] != commit or run["headBranch"] != branch
            or run["status"] != "completed" or run["conclusion"] != "success"):
        raise ValueError(f"The latest GitHub run for {branch} did not succeed")
    identity = json.loads(command("gh", "api", f"repos/{REPO}/actions/runs/{run['databaseId']}"))
    if (str(identity["actor"]["id"]) != OWNER or str(identity["triggering_actor"]["id"]) != OWNER
            or identity["run_attempt"] != run["attempt"] or identity["conclusion"] != "success"):
        raise ValueError(f"GitHub changed the run or the owner did not approve it on {branch}")
    jobs = json.loads(command("gh", "run", "view", run["databaseId"], "--repo", REPO, "--json", "jobs"))["jobs"]
    completed = {job["name"] for job in jobs if job["status"] == "completed" and job["conclusion"] == "success"}
    required = REQUIRED_JOBS | ({"Опубликовать комплект кандидата"} if branch == "test" else set())
    if not required <= completed:
        raise ValueError(f"Required GitHub jobs are missing on {branch}")
    bundle, stand = storage / branch / "bundle", storage / branch / "stand"
    command("gh", "run", "download", run["databaseId"], "--repo", REPO,
            "--name", f"candidate-{commit}", "--dir", bundle)
    command("gh", "run", "download", run["databaseId"], "--repo", REPO,
            "--name", f"stand-self-hosted-{commit}-{run['attempt']}", "--dir", stand)
    images, reference = read_bundle(bundle, commit)
    stand_evidence(read_json(stand / "report.json"), images, reference, commit, branch)
    return bundle, reference, run["url"]


def single_compose(prod_text, images):
    """Собирает самодостаточный Compose выпуска: образы по digest, без сборки из исходников."""
    document = yaml.safe_load(prod_text)
    for role in PRODUCTION:
        service = document["services"][SERVICES[role]]
        service["image"] = images[role]
        service.pop("build", None)
    return yaml.safe_dump(document, sort_keys=False, allow_unicode=True)


def prepare(bundle, commit, version, output, registry=REGISTRY):
    images, reference = read_bundle(bundle, commit, registry)
    output.mkdir(parents=True, exist_ok=True)
    archive_path = output / f"packcall-{version}.zip"
    readme = (
        f"# PackCall {version}\n\n"
        f"Ревизия исходников `{commit}`.\n\n"
        "Установите Docker Compose. Скопируйте `docker-compose.env` в `.env` "
        "и задайте сложный пароль PostgreSQL. Храните `.env` на целевой машине. "
        "Если GHCR запросит доступ, войдите в реестр с правом чтения пакетов.\n\n"
        f"```bash\n{COMPOSE_ARGS} up -d --no-build\n```\n\n"
        "Перед обновлением остановите приём новых задач и сохраните резервную копию PostgreSQL. "
        "Используйте прежнее имя проекта и настройки окружения. "
        "Выполните ту же команду из каталога нового комплекта. Проверьте API и панель.\n\n"
        "Для отката с совместимой схемой запустите прежний комплект. "
        "При несовместимой схеме восстановите проверенную копию в отдельный пустой том. "
        "Проверьте восстановленные данные перед переключением трафика.\n"
    )
    with tempfile.TemporaryDirectory(dir=output) as temporary:
        extracted = Path(temporary)
        checkout_bundle(bundle, extracted)
        compose = single_compose((extracted / "docker-compose.prod.yml").read_text(encoding="utf-8"), images)
        sources = ["docker-compose.env", "config/appsettings.packcall.json"]
        sources += [item.relative_to(extracted).as_posix()
                    for item in (extracted / "src/PackCall.Ui").rglob("*") if item.is_file()]
        staged = extracted / archive_path.name
        with ZipFile(staged, "w") as archive:
            def write(name, data):
                entry = ZipInfo(name)
                entry.compress_type = ZIP_DEFLATED
                entry.external_attr = 0o644 << 16
                archive.writestr(entry, data)

            write("docker-compose.yml", compose.encode())
            for name in sorted(sources):
                write(name, (extracted / name).read_bytes())
            write("README.md", readme.encode())
            write(MANIFEST, (bundle / MANIFEST).read_bytes())
            write(REFERENCE, (reference + "\n").encode())
        digest = sha256(staged)
        if archive_path.exists() and sha256(archive_path) != digest:
            raise ValueError("The output already contains a different kit")
        checksums = output / "SHA256SUMS"
        checksum_line = f"{digest.split(':')[1]}  {archive_path.name}\n"
        if checksums.exists() and checksums.read_text(encoding="ascii") != checksum_line:
            raise ValueError("The output already contains different checksums")
        if not archive_path.exists():
            staged.replace(archive_path)
        if not checksums.exists():
            checksums.write_text(checksum_line, encoding="ascii", newline="\n")
    return archive_path, checksums


def release_assets(tag, commit, notes, assets, apply):
    tag_ref = f"refs/tags/{tag}"
    remote = dict(line.split()[::-1] for line in command(
        "git", "ls-remote", "--tags", "origin", tag_ref, tag_ref + "^{}",
    ).splitlines())
    if remote and remote.get(tag_ref + "^{}") != commit:
        raise ValueError("The remote tag must be annotated and resolve to the approved SHA")
    local = command("git", "for-each-ref", "--format=%(objecttype) %(*objectname)", tag_ref)
    if local and local != f"tag {commit}":
        raise ValueError("A different local tag already exists")
    previous = command(
        "gh", "release", "view", tag, "--repo", REPO,
        "--json", "isDraft,isPrerelease,tagName,body,assets", missing=True,
    )
    prerelease = "-" in tag
    expected_body = notes.read_text(encoding="utf-8").strip()
    existing = json.loads(previous) if previous else None
    if existing and (existing["tagName"] != tag or existing["isPrerelease"] != prerelease
                     or existing["body"].replace("\r\n", "\n").strip() != expected_body):
        raise ValueError("Existing GitHub Release has different metadata or notes")
    available = {asset["name"] for asset in existing["assets"]} if existing else set()
    if available - {asset.name for asset in assets}:
        raise ValueError("Existing GitHub Release contains unexpected assets")
    if not apply:
        print(f"Validated {tag} for {commit}. Pass --apply to publish.")
        return
    if not remote:
        if not local:
            command("git", "tag", "-a", tag, "-m", f"PackCall {tag}", commit)
        command("git", "push", "--no-follow-tags", f"--force-with-lease={tag_ref}:", "origin", f"{tag_ref}:{tag_ref}")
    if not existing:
        classification = ("--prerelease",) if prerelease else ()
        command("gh", "release", "create", tag, "--repo", REPO, "--verify-tag", "--draft",
                "--title", f"PackCall {tag}", "--notes-file", notes, *classification)
        existing = {"isDraft": True}
    pending = []
    with tempfile.TemporaryDirectory() as temporary:
        for asset in assets:
            if asset.name in available:
                command("gh", "release", "download", tag, "--repo", REPO, "--pattern", asset.name, "--dir", temporary)
                if sha256(Path(temporary) / asset.name) != sha256(asset):
                    raise ValueError(f"Existing release asset has a different digest: {asset.name}")
            else:
                pending.append(asset)
    if pending and not existing["isDraft"]:
        raise ValueError("The published release is missing required assets")
    if pending:
        command("gh", "release", "upload", tag, "--repo", REPO, *pending)
    if existing["isDraft"]:
        command("gh", "release", "edit", tag, "--repo", REPO, "--draft=false")
    print(f"https://github.com/{REPO}/releases/tag/{tag}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("prepare", "promote", "publish"))
    parser.add_argument("--commit", required=True)
    parser.add_argument("--tag")
    parser.add_argument("--bundle", type=Path)
    parser.add_argument("--local-report", type=Path)
    parser.add_argument("--notes", type=Path)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--apply", action="store_true")
    args = parser.parse_args()
    commit = args.commit
    if not SHA.fullmatch(commit):
        parser.error("--commit requires the full SHA")
    if args.mode != "promote" and (not args.tag or not VERSION.fullmatch(args.tag) or not args.output):
        parser.error("prepare and publish require a version tag and an output directory")
    try:
        if args.mode == "prepare":
            if not args.bundle or args.apply:
                parser.error("prepare requires --bundle and only writes local files")
            for artifact in prepare(args.bundle.resolve(), commit, args.tag, args.output.resolve()):
                print(artifact)
            return 0
        if not args.local_report:
            parser.error("promote and publish require --local-report")
        if args.mode == "publish" and not args.notes:
            parser.error("publish requires an owner-approved --notes file")
        check_origin()
        command("git", "fetch", "--no-tags", "origin")
        if command("git", "log", "-1", "--format=%(trailers:key=PackCall-CI-Rehearsal,valueonly)", commit):
            raise ValueError("A rehearsal candidate cannot be promoted or released")
        if command("gh", "api", "user", "--jq", ".id") != OWNER:
            raise ValueError("This operation requires the repository owner")
        local_evidence(args.local_report, commit)
        parents = command("git", "show", "-s", "--format=%P", commit).split()
        heads = branch_heads()
        master = check_transition(heads, commit, parents, args.mode == "publish")
        with tempfile.TemporaryDirectory() as temporary:
            work = Path(temporary)
            _, test_reference, test_url = github_evidence("test", commit, work)
            if args.mode == "promote":
                if args.apply and master != commit:
                    check_transition(branch_heads(), commit, parents)
                    command("git", "push", "--no-follow-tags", f"--force-with-lease=refs/heads/master:{master}",
                            "origin", f"{commit}:refs/heads/master")
                print(f"Validated fast-forward for {commit}. Test evidence: {test_url}")
            else:
                bundle, master_reference, master_url = github_evidence("master", commit, work)
                if test_reference != master_reference or branch_heads() != heads:
                    raise ValueError("The approved bundle or branch heads changed")
                assets = prepare(bundle, commit, args.tag, args.output.resolve())
                approved_notes = args.notes.read_text(encoding="utf-8").strip()
                if not approved_notes:
                    raise ValueError("Release notes are empty")
                notes = work / "notes.md"
                notes.write_text(
                    f"# PackCall {args.tag}\n\nРевизия исходников `{commit}`.\n\n"
                    f"{approved_notes}\n\n[Проверки test]({test_url}) · [Проверки master]({master_url})\n",
                    encoding="utf-8",
                )
                release_assets(args.tag, commit, notes, assets, args.apply)
        return 0
    except (OSError, KeyError, TypeError, ValueError, subprocess.SubprocessError) as error:
        print(f"Release blocked: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
