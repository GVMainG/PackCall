import argparse
import json
import subprocess
import sys
import time
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "Emulators" / "Telegram"))
from emulator import LOST_REPLY, RATE_LIMITED_NO_DELAY, RATE_LIMITED_ONCE, SLOW_REPLY


def request(url, payload=None):
    body = None if payload is None else json.dumps(payload).encode()
    with urlopen(Request(url, body, {"Content-Type": "application/json"}), timeout=5) as response:
        return json.load(response)


def wait_for(check, description):
    deadline = time.monotonic() + 30
    while time.monotonic() < deadline:
        try:
            if check():
                return
        except (URLError, TimeoutError) as error:
            if isinstance(error, HTTPError) and error.code < 500:
                raise
        time.sleep(0.25)
    raise AssertionError(f"Timed out: {description}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("project", help="Name of the running local Compose project")
    parser.add_argument("--compose-file", default="docker-compose.test.yml")
    parser.add_argument("--smoke", action="store_true", help="run only the successful mixed campaign")
    parser.add_argument("--paid-budget", action="store_true", help="run the paid campaign budget check")
    args = parser.parse_args()
    compose_args = ["docker", "compose", "-p", args.project, "-f", args.compose_file]

    def compose(*args):
        return subprocess.check_output([*compose_args, *args], text=True, encoding="utf-8", timeout=15)

    api = "http://" + compose("port", "packcall.api", "8080").strip() + "/api"

    def worker_logs():
        return compose("logs", "--no-color", "packcall.worker")

    def check_campaign(case, chat_id, exception=None, *, completes_after_retry=False, deferred=False):
        email = f"telegram-{uuid4().hex}@example.test"
        contact = request(api + "/contacts", {"channels": [
            {"channel": "email", "address": email}, {"channel": "telegram", "address": str(chat_id)},
        ]})
        campaign = request(api + "/campaigns", {
            "name": case, "messageText": "Local campaign", "selection": "contactIds",
            "contactIds": [contact["id"]], "channels": ["email", "telegram"],
            "operators": [{"channel": "email", "name": "EmailMockAgnosticHttp"},
                          {"channel": "telegram", "name": "telegram-bot"}],
        })
        path = api + "/campaigns/" + campaign["id"]

        def deliveries():
            items = request(path + "/deliveries")["items"]
            assert len(items) == 2 and all(item["recipientId"] == contact["id"] for item in items), items
            return {item["recipientEmail"]: item["status"] for item in items}

        assert deliveries() == {email: "Waiting", str(chat_id): "Waiting"}
        before = worker_logs().count(exception) if exception else 0
        request(path + "/start", {})
        if exception:
            wait_for(lambda: worker_logs().count(exception) > before, case)
        remains_pending = exception and not completes_after_retry
        telegram_status = "Waiting" if deferred else "InProgress" if remains_pending else "Sent"
        expected = {email: "Sent", str(chat_id): telegram_status}
        wait_for(lambda: deliveries() == expected, f"{case} expected {expected}")
        status = "InProgress" if remains_pending else "Completed"
        wait_for(lambda: request(path)["campaign"]["status"] == status, f"{case}: {status}")
        print(f"PASS {case}: {expected[email]} / {expected[str(chat_id)]}", flush=True)

    wait_for(lambda: request(api + "/channels") == ["email", "telegram"], "API readiness")
    if args.paid_budget:
        broadcast = next(item["broadcast"] for item in request(api + "/operators") if item["name"] == "telegram-bot")
        assert broadcast["mode"] == "paid", broadcast
        campaign_paths = []
        for _ in range(2):
            contacts = []
            for _ in range(2):
                chat_id = 1_000_000 + uuid4().int % 1_000_000_000
                contact = request(api + "/contacts", {"channels": [
                    {"channel": "telegram", "address": str(chat_id)},
                ]})
                contacts.append(contact["id"])
            campaign = request(api + "/campaigns", {
                "name": "Last Stars reservation", "messageText": "Local campaign", "selection": "contactIds",
                "contactIds": contacts, "channels": ["telegram"], "telegramBudgetStars": 0.1,
            })
            campaign_paths.append(api + "/campaigns/" + campaign["id"])
        for path in campaign_paths:
            request(path + "/start", {})
        for path in campaign_paths:
            wait_for(lambda: request(path)["campaign"]["status"] == "Completed", "paid campaign completion")
            details = request(path)
            assert details["deliveries"]["sent"] == 1 and details["deliveries"]["failed"] == 1, details
            assert details["campaign"]["telegramReservedStars"] == 0.1, details
        print("PASS paid_budget: each campaign reserved 0.1 Stars and sent one message", flush=True)
        return
    check_campaign("mixed_success", 100000 + uuid4().int % 800000)
    if args.smoke:
        return
    check_campaign("mixed_429_retry_after", RATE_LIMITED_ONCE, "TelegramRateLimited", completes_after_retry=True)
    check_campaign("mixed_lost_reply", LOST_REPLY, "TestOperatorTransportException")
    check_campaign("mixed_timeout", SLOW_REPLY, "TestOperatorTimeoutException")
    check_campaign("mixed_429_no_retry_after", RATE_LIMITED_NO_DELAY, "срок отсутствует", deferred=True)


if __name__ == "__main__":
    main()
