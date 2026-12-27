import json
import socket
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from threading import Lock

SEND_PATH = "/ru/transactional/api/v1/email/send.json"
API_KEY = "0"
DEDUP_WINDOW = 60


def error(code, message):
    return {"status": "error", "code": code, "message": message}


class Emulator:
    """Состояние эмулятора Unisender Go: виртуальные часы, минутное окно дедупликации и журнал запросов."""

    def __init__(self):
        self.lock = Lock()
        self.now = 0
        self.job_seq = 0
        self.accepted = {}
        self.rate_seen = set()
        self.lost_seen = set()
        self.requests = []

    def advance(self, seconds):
        with self.lock:
            self.now += seconds

    def send(self, api_key, payload):
        """Обрабатывает email/send.json; кортеж (None, None, {}) означает приём запроса с разрывом соединения."""
        if api_key != API_KEY:
            return 401, error(401, "invalid api key"), {}
        try:
            message = payload["message"]
            recipients = message["recipients"]
            email = recipients[0]["email"]
            plaintext = message["body"]["plaintext"]
            subject = message["subject"]
            from_email = message["from_email"]
            key = message["idempotence_key"]
            if (not isinstance(recipients, list) or not recipients
                    or not isinstance(email, str) or "@" not in email
                    or not isinstance(plaintext, str) or not plaintext
                    or not isinstance(subject, str) or not subject
                    or not isinstance(from_email, str) or not from_email
                    or not isinstance(key, str) or not 1 <= len(key) <= 64):
                raise ValueError
        except (TypeError, KeyError, IndexError, ValueError):
            return 400, error(400, "invalid request"), {}

        with self.lock:
            self.requests.append({"email": email, "idempotence_key": key})
            known = self.accepted.get(key)
            if known is not None and self.now - known[1] < DEDUP_WINDOW:
                return 400, error(1573, "duplicate idempotence_key"), {}
            # Сценарий задаётся local-part адреса; неизвестный local-part ведёт себя как ok.
            scenario = email.split("@", 1)[0]
            if scenario == "fail":
                self.job_seq += 1
                job_id = f"job-{self.job_seq}"
                # Задание принято (200 с job_id): ключ участвует в дедупликации, как в успешной ветке.
                self.accepted[key] = (job_id, self.now)
                return 200, {"status": "success", "job_id": job_id,
                             "emails": [], "failed_emails": {email: "invalid"}}, {}
            if scenario == "reject":
                return 400, error(204, "all recipients failed"), {}
            if scenario == "ratenoheader":
                return 429, error(429, "too many requests"), {}
            if scenario == "rate" and key not in self.rate_seen:
                self.rate_seen.add(key)
                return 429, error(429, "too many requests"), {"Retry-After": "2"}
            # lost: первый запрос ключа принимается и соединение рвётся; повтор после окна успешен.
            if scenario == "lost" and key not in self.lost_seen:
                self.lost_seen.add(key)
                self.job_seq += 1
                self.accepted[key] = (f"job-{self.job_seq}", self.now)
                return None, None, {}
            self.job_seq += 1
            job_id = f"job-{self.job_seq}"
            self.accepted[key] = (job_id, self.now)
            return 200, {"status": "success", "job_id": job_id,
                         "emails": [email], "failed_emails": {}}, {}


class Handler(BaseHTTPRequestHandler):
    def log_message(self, format, *args):
        pass

    def reply(self, status, body, extra=None):
        encoded = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(encoded)))
        for name, value in (extra or {}).items():
            self.send_header(name, value)
        self.end_headers()
        self.wfile.write(encoded)

    def do_GET(self):
        if self.path == "/healthz":
            self.reply(200, {"ok": True})
        elif self.path == "/requests":
            with self.server.emulator.lock:
                self.reply(200, {"requests": list(self.server.emulator.requests)})
        else:
            self.reply(404, error(404, "not found"))

    def do_POST(self):
        try:
            size = int(self.headers.get("Content-Length", "0"))
            if not 0 < size <= 65536:
                raise ValueError
            payload = json.loads(self.rfile.read(size))
        except (ValueError, TypeError):
            self.reply(400, error(400, "invalid request"))
            return
        if self.path == "/control/advance":
            seconds = payload.get("seconds") if isinstance(payload, dict) else None
            if isinstance(seconds, bool) or not isinstance(seconds, (int, float)) or seconds < 0:
                self.reply(400, error(400, "invalid seconds"))
                return
            self.server.emulator.advance(seconds)
            self.reply(200, {"ok": True, "now": self.server.emulator.now})
            return
        if self.path != SEND_PATH:
            self.reply(404, error(404, "not found"))
            return
        status, body, extra = self.server.emulator.send(self.headers.get("X-API-KEY", ""), payload)
        if status is None:
            self.connection.shutdown(socket.SHUT_RDWR)
            return
        try:
            self.reply(status, body, extra)
        except (BrokenPipeError, ConnectionResetError):
            pass


if __name__ == "__main__":
    with ThreadingHTTPServer(("0.0.0.0", 8000), Handler) as server:
        server.emulator = Emulator()
        server.serve_forever()