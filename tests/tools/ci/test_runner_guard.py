"""Exercise the allowlist without a registered runner or a GitHub token."""

import importlib.util
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[3]
spec = importlib.util.spec_from_file_location("packcall_guard", ROOT / "scripts/runner/guard.py")
guard = importlib.util.module_from_spec(spec)
spec.loader.exec_module(guard)


class RunnerGuardTests(unittest.TestCase):
    def fixture(self, branch="test", attempt=1):
        ref = f"refs/heads/{branch}"
        sha = "a" * 40
        env = {
            "GITHUB_EVENT_NAME": "push", "GITHUB_REF_TYPE": "branch", "GITHUB_REF": ref,
            "GITHUB_REPOSITORY": guard.REPOSITORY, "GITHUB_REPOSITORY_ID": str(guard.REPOSITORY_ID),
            "GITHUB_ACTOR_ID": str(guard.OWNER_ID), "GITHUB_SHA": sha, "GITHUB_WORKFLOW_SHA": sha,
            "GITHUB_WORKFLOW_REF": f"{guard.REPOSITORY}/{guard.WORKFLOW}@{ref}",
            "GITHUB_RUN_ID": "901", "GITHUB_RUN_ATTEMPT": str(attempt),
        }
        event = {
            "deleted": False, "ref": ref, "after": sha,
            "sender": {"id": guard.OWNER_ID}, "repository": {"id": guard.REPOSITORY_ID},
        }
        responses = {
            f"actions/runs/901/attempts/{attempt}": {
                "id": 901, "run_attempt": attempt, "event": "push", "path": guard.WORKFLOW,
                "head_branch": branch, "head_sha": sha, "repository": {"id": guard.REPOSITORY_ID},
                "actor": {"id": guard.OWNER_ID}, "triggering_actor": {"id": guard.OWNER_ID},
            },
            f"git/ref/heads/{branch}": {"ref": ref, "object": {"type": "commit", "sha": sha}},
        }
        return env, event, responses

    def test_owner_push_and_rerun(self):
        for branch in ("test", "master"):
            for attempt in (1, 2):
                with self.subTest(branch=branch, attempt=attempt):
                    env, event, responses = self.fixture(branch, attempt)
                    self.assertTrue(guard.check_job(env, event, responses.__getitem__))

    def test_ref_identity_and_event_rejections(self):
        cases = {
            "dev": ("GITHUB_REF", "refs/heads/dev"),
            "tag": ("GITHUB_REF_TYPE", "tag"),
            "fork": ("GITHUB_REPOSITORY_ID", "0"),
            "pull_request": ("GITHUB_EVENT_NAME", "pull_request"),
            "manual": ("GITHUB_EVENT_NAME", "workflow_dispatch"),
            "other_owner": ("GITHUB_ACTOR_ID", "0"),
            "other_workflow": ("GITHUB_WORKFLOW_REF", ".github/workflows/other.yml"),
            "workflow_sha": ("GITHUB_WORKFLOW_SHA", "b" * 40),
        }
        for name, (key, value) in cases.items():
            with self.subTest(name=name):
                env, event, _ = self.fixture()
                env[key] = value
                self.assertFalse(guard.check_job(env, event, self.fail))

    def test_push_payload_and_current_sha_rejections(self):
        for updated in ({"deleted": True}, {"sender": {"id": 0}}, {"after": "b" * 40}):
            with self.subTest(updated=updated):
                env, event, _ = self.fixture()
                event.update(updated)
                self.assertFalse(guard.check_job(env, event, self.fail))
        env, event, responses = self.fixture(attempt=2)
        responses["actions/runs/901/attempts/2"]["triggering_actor"]["id"] = 0
        self.assertFalse(guard.check_job(env, event, responses.__getitem__))
        responses["actions/runs/901/attempts/2"]["triggering_actor"]["id"] = guard.OWNER_ID
        responses["git/ref/heads/test"]["object"]["sha"] = "b" * 40
        self.assertFalse(guard.check_job(env, event, responses.__getitem__))
