import json
import math
import os
import socket
import time
from collections import defaultdict, deque
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from threading import Lock


SEND_PATH = "/botpackcall-fake/sendMessage"
GET_ME_PATH = "/botpackcall-fake/getMe"
RATE_LIMITED, RATE_LIMITED_NO_DELAY, SLOW_REPLY, LOST_REPLY = range(900001, 900005)
RATE_LIMITED_ONCE = 900005
RECOVERY_PROBE = 900006


class Quotas:
    def __init__(self, paid=False, clock=time.monotonic):
        self.paid = paid
        self.clock = clock
        self.lock = Lock()
        self.bot = deque()
        self.chats = defaultdict(deque)
        self.message_id = 0
        self.tenths_of_stars = 0
        self.retry_after_at = None
        self.recovery_probe_started = False

    def hold_first_recovery_probe(self):
        with self.lock:
            if self.recovery_probe_started:
                return False
            self.recovery_probe_started = True
            return True

    def accept(self, chat_id, paid):
        with self.lock:
            now = self.clock()
            if chat_id == RATE_LIMITED_ONCE:
                if self.retry_after_at is None:
                    self.retry_after_at = now + 2
                if now < self.retry_after_at:
                    return 429, error(429, math.ceil(self.retry_after_at - now))
            chat = self.chats[chat_id]
            group = chat_id < 0  # The fixture uses negative synthetic IDs for groups.
            for timestamps, retention in ((self.bot, 1), (chat, 60 if group else 1)):
                while timestamps and timestamps[0] <= now - retention:
                    timestamps.popleft()

            limits = [(self.bot, 1, 1000 if paid else 30), (chat, 1, 1)]
            if group:
                limits.append((chat, 60, 20))

            delay = 0
            for timestamps, window, limit in limits:
                if len(timestamps) >= limit and timestamps[-limit] > now - window:
                    delay = max(delay, math.ceil(timestamps[-limit] + window - now))
            if delay:
                return 429, error(429, delay)

            if paid and len(self.bot) >= 30:
                self.tenths_of_stars += 1
            self.bot.append(now)
            chat.append(now)
            self.message_id += 1
            # Чат из ответа нужен Worker для сверки позднего подтверждения.
            return 200, {"ok": True, "result": {"message_id": self.message_id, "chat": {"id": chat_id}}}


def error(code, retry_after=None):
    body = {"ok": False, "error_code": code}
    if retry_after is not None:
        body["parameters"] = {"retry_after": retry_after}
    return body


class Handler(BaseHTTPRequestHandler):
    def log_message(self, format, *args):
        pass

    def reply(self, status, body):
        encoded = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(encoded)))
        self.end_headers()
        self.wfile.write(encoded)

    def do_GET(self):
        if self.path == "/healthz":
            self.reply(200, {"ok": True})
        else:
            self.reply(404, error(404))

    def do_POST(self):
        if self.path == GET_ME_PATH:
            self.rfile.read(int(self.headers.get("Content-Length", "0")))
            self.reply(200, {"ok": True, "result": {"id": 1, "is_bot": True}})
            return
        if self.path != SEND_PATH:
            self.reply(404, error(404))
            return
        try:
            size = int(self.headers.get("Content-Length", "0"))
            if not 0 < size <= 65536:
                raise ValueError
            payload = json.loads(self.rfile.read(size))
            chat_id, message, paid = payload["chat_id"], payload["text"], payload.get("allow_paid_broadcast", False)
            if (type(chat_id) is not int or chat_id == 0 or not -(2**63) <= chat_id < 2**63
                    or not isinstance(message, str) or not 1 <= len(message) <= 4096 or type(paid) is not bool):
                raise ValueError
        except (ValueError, TypeError, KeyError):
            self.reply(400, error(400))
            return

        quotas = self.server.quotas
        if paid and not quotas.paid:
            self.reply(403, error(403))
            return
        if chat_id in (RATE_LIMITED, RATE_LIMITED_NO_DELAY):
            self.reply(429, error(429, 2 if chat_id == RATE_LIMITED else None))
            return
        if chat_id == RECOVERY_PROBE and quotas.hold_first_recovery_probe():
            print("TelegramRecoveryProbeStarted", flush=True)
            time.sleep(8)
            self.close_connection = True
            return

        status, body = quotas.accept(chat_id, paid)
        if status == 200 and chat_id == LOST_REPLY:
            self.connection.shutdown(socket.SHUT_RDWR)
            return
        if status == 200 and chat_id == SLOW_REPLY:
            time.sleep(6)  # The fake adapter times out after five seconds.
        try:
            self.reply(status, body)
        except (BrokenPipeError, ConnectionResetError):
            pass


if __name__ == "__main__":
    profile = os.environ.get("TELEGRAM_MOCK_PROFILE", "free")
    if profile not in ("free", "paid"):
        raise SystemExit("TELEGRAM_MOCK_PROFILE must be free or paid")
    with ThreadingHTTPServer(("0.0.0.0", 8000), Handler) as server:
        server.quotas = Quotas(paid=profile == "paid")
        server.serve_forever()
