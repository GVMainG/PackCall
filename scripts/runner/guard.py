#!/usr/bin/env python3
"""Verify the GitHub job identity before an isolated runner starts its steps."""

import json
import os
from pathlib import Path
import re
import sys
import urllib.request


REPOSITORY = "GVMainG/PackCall"
REPOSITORY_ID = 1305985563
OWNER_ID = 118634035
WORKFLOW = ".github/workflows/packcall.yml"
BRANCHES = {"refs/heads/test", "refs/heads/master"}


def github(resource):
    request = urllib.request.Request(
        f"https://api.github.com/repos/{REPOSITORY}/{resource}",
        headers={"Accept": "application/vnd.github+json", "User-Agent": "PackCall-runner-guard"},
    )
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    with opener.open(request, timeout=8) as response:
        return json.load(response)


def check_job(env, event, fetch):
    ref = env.get("GITHUB_REF", "")
    commit = env.get("GITHUB_SHA", "")
    run_id = env.get("GITHUB_RUN_ID", "")
    attempt = env.get("GITHUB_RUN_ATTEMPT", "")
    if (
        env.get("GITHUB_EVENT_NAME") != "push"
        or env.get("GITHUB_REF_TYPE") != "branch"
        or ref not in BRANCHES
        or env.get("GITHUB_REPOSITORY") != REPOSITORY
        or env.get("GITHUB_REPOSITORY_ID") != str(REPOSITORY_ID)
        or env.get("GITHUB_ACTOR_ID") != str(OWNER_ID)
        or env.get("GITHUB_WORKFLOW_REF") != f"{REPOSITORY}/{WORKFLOW}@{ref}"
        or env.get("GITHUB_WORKFLOW_SHA") != commit
        or not re.fullmatch(r"[a-f0-9]{40}", commit)
        or not re.fullmatch(r"[1-9][0-9]{0,19}", run_id)
        or not re.fullmatch(r"[1-9][0-9]{0,9}", attempt)
    ):
        return False
    if (
        event["deleted"] is not False
        or event["ref"] != ref
        or event["after"] != commit
        or event["sender"]["id"] != OWNER_ID
        or event["repository"]["id"] != REPOSITORY_ID
    ):
        return False
    branch = ref.removeprefix("refs/heads/")
    run = fetch(f"actions/runs/{run_id}/attempts/{attempt}")
    if (
        run["id"] != int(run_id)
        or run["run_attempt"] != int(attempt)
        or run["repository"]["id"] != REPOSITORY_ID
        or run["event"] != "push"
        or run["path"] != WORKFLOW
        or run["head_branch"] != branch
        or run["head_sha"] != commit
        or run["actor"]["id"] != OWNER_ID
        or run["triggering_actor"]["id"] != OWNER_ID
    ):
        return False
    head = fetch(f"git/ref/heads/{branch}")
    return head["ref"] == ref and head["object"]["type"] == "commit" and head["object"]["sha"] == commit


def main():
    try:
        event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text(encoding="utf-8"))
        allowed = check_job(os.environ, event, github)
    except (OSError, KeyError, TypeError, ValueError):
        allowed = False
    if not allowed:
        print("PackCall runner: job denied", file=sys.stderr)
        return 1
    print("PackCall runner: owner push and current commit verified")
    return 0


if __name__ == "__main__":
    sys.exit(main())
