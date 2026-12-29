import http.client
import json
import os
import sys
from pathlib import Path
from uuid import uuid4

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "Emulators" / "Telegram"))
from emulator import RATE_LIMITED, RATE_LIMITED_NO_DELAY, SEND_PATH


def send(chat_id, **fields):
    connection = http.client.HTTPConnection("127.0.0.1", 8000, timeout=3)
    try:
        connection.request("POST", SEND_PATH, json.dumps({"chat_id": chat_id, "text": "probe", **fields}))
        response = connection.getresponse()
        return response.status, json.load(response)
    finally:
        connection.close()


def main():
    profile = os.environ["TELEGRAM_MOCK_PROFILE"]
    chat = 1_000_000 + uuid4().int % 1_000_000_000
    status, body = send(chat)
    assert status == 200 and body["ok"] and body["result"]["message_id"] > 0, (status, body)
    status, body = send(chat + 1, allow_paid_broadcast=True)
    assert status == (200 if profile == "paid" else 403), (status, body)
    assert send(RATE_LIMITED) == (429, {"ok": False, "error_code": 429, "parameters": {"retry_after": 2}})
    assert send(RATE_LIMITED_NO_DELAY) == (429, {"ok": False, "error_code": 429})
    print(f"PASS wire_profile_{profile}")


if __name__ == "__main__":
    main()
