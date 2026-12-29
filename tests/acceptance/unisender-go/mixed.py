import argparse
import json
import subprocess
import time
from http.client import HTTPException
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4


def request(url, payload=None, method=None):
    body = None if payload is None else json.dumps(payload).encode()
    with urlopen(Request(url, body, {"Content-Type": "application/json"}, method=method), timeout=10) as response:
        return json.load(response)


def wait_for(check, description, timeout=60):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            if check():
                return
        except (URLError, TimeoutError, ConnectionError, HTTPException) as error:
            if isinstance(error, HTTPError) and error.code < 500:
                raise
        time.sleep(0.5)
    raise AssertionError(f"Timed out: {description}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("project", help="Name of the running local Compose project")
    project = parser.parse_args().project
    compose_args = ["docker", "compose", "-p", project,
                    "-f", "docker-compose.test.yml", "-f", "tests/acceptance/unisender-go/docker-compose.test-unisender-go.yml"]

    def compose(*args):
        return subprocess.check_output([*compose_args, *args], text=True, encoding="utf-8", timeout=60)

    api = "http://" + compose("port", "packcall.api", "8080").strip() + "/api"

    def worker_logs():
        return compose("logs", "--no-color", "packcall.worker")

    def emulator(method, path, payload=None):
        # Эмулятор доступен только из внутренней сети: ходим в него через exec собственного контейнера.
        code = (
            "import json,sys,urllib.request;"
            "data=None if sys.argv[2]=='null' else sys.argv[2].encode();"
            "req=urllib.request.Request('http://127.0.0.1:8000'+sys.argv[1],data=data,"
            "headers={'Content-Type':'application/json'},method=sys.argv[3]);"
            "print(urllib.request.urlopen(req,timeout=5).read().decode())"
        )
        return json.loads(compose("exec", "-T", "packcall.test-unisender-go", "python", "-B", "-c",
                                  code, path, json.dumps(payload), method))

    def sql(query):
        return compose("exec", "-T", "packcall.db", "sh", "-c",
                       'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -At -c "$1"', "sh", query).strip()

    def journal():
        return emulator("GET", "/requests")["requests"]

    def terminal_results(delivery_id):
        rows = sql("select new_status || ':' || coalesce(operator_result,'') "
                   f"from delivery_status_journal where delivery_id='{delivery_id}' "
                   "and new_status in (2,-1) order by occurred_at, id")
        return [row for row in rows.splitlines() if row]

    def create_campaign(case, addresses, included=None):
        contacts = [request(api + "/contacts", {"channels": [{"channel": "email", "address": address}]})
                    for address in addresses]
        campaign = request(api + "/campaigns", {
            "name": case, "messageText": "Local Unisender Go campaign", "selection": "contactIds",
            "contactIds": [contacts[index]["id"] for index in (included if included is not None else range(len(contacts)))],
            "channels": ["email"],
            "operators": [{"channel": "email", "name": "UnisenderGo"}],
        })
        return contacts, api + "/campaigns/" + campaign["id"]

    def deliveries(path):
        items = request(path + "/deliveries")["items"]
        assert len(items) >= 1, items
        return items

    def wait_status(path, expected, case, timeout=60):
        wait_for(lambda: [item["status"] for item in deliveries(path)] == expected,
                 f"{case} expected {expected}", timeout)

    def start_and_wait(path, case, expected, timeout=60):
        wait_status(path, ["Waiting"] * len(expected), case)
        request(path + "/start", {})
        wait_status(path, expected, case, timeout)

    def campaign_status(path, expected, case):
        wait_for(lambda: request(path)["campaign"]["status"] == expected, f"{case}: campaign {expected}")

    wait_for(lambda: request(api + "/channels") == ["email", "telegram"], "API readiness")
    operators = request(api + "/operators")
    assert {"channel": "email", "name": "UnisenderGo"} in operators, operators

    # Приём: одна доставка Sent, job_id в журнале Worker, ключ идемпотентности равен DeliveryId.
    _, path = create_campaign("unisender_success", ["ok@example.test"])
    start_and_wait(path, "unisender_success", ["Sent"])
    campaign_status(path, "Completed", "unisender_success")
    delivery = deliveries(path)[0]
    wait_for(lambda: f"UnisenderGo accepted delivery {delivery['id']}" in worker_logs(),
             "unisender_success: job_id в журнале Worker")
    assert {"email": "ok@example.test", "idempotence_key": delivery["id"]} in journal()
    assert terminal_results(delivery["id"]) == ["2:AcceptedByProvider"], terminal_results(delivery["id"])
    print("PASS unisender_success: Sent, job_id в журнале, ключ = DeliveryId", flush=True)

    # Поадресный отказ и отказ всем: ровно одна терминальная запись Failed с безопасным кодом.
    for case, address in (("unisender_per_address_failure", "fail@example.test"),
                          ("unisender_reject_all", "reject@example.test")):
        _, path = create_campaign(case, [address])
        start_and_wait(path, case, ["Failed"])
        campaign_status(path, "Completed", case)
        delivery = deliveries(path)[0]
        assert terminal_results(delivery["id"]) == ["-1:UnisenderGoRejected"], terminal_results(delivery["id"])
        print(f"PASS {case}: Failed, UnisenderGoRejected", flush=True)

    # Квота с паузой: отложенный захват, затем Sent после повтора.
    _, path = create_campaign("unisender_rate_retry_after", ["rate@example.test"])
    wait_status(path, ["Waiting"], "unisender_rate_retry_after")
    request(path + "/start", {})
    wait_for(lambda: "UnisenderGoRateLimited" in worker_logs(), "unisender_rate_retry_after: пауза")
    wait_status(path, ["InProgress"], "unisender_rate_retry_after")
    wait_status(path, ["Sent"], "unisender_rate_retry_after", timeout=90)
    campaign_status(path, "Completed", "unisender_rate_retry_after")
    print("PASS unisender_rate_retry_after: InProgress -> Sent после паузы", flush=True)

    # Квота без заголовка: исход неизвестен, терминальной записи нет.
    _, path = create_campaign("unisender_rate_no_header", ["ratenoheader@example.test"])
    wait_status(path, ["Waiting"], "unisender_rate_no_header")
    request(path + "/start", {})
    wait_for(lambda: "TestOperatorProtocolException" in worker_logs(), "unisender_rate_no_header: протокол-исключение")
    wait_status(path, ["InProgress"], "unisender_rate_no_header")
    time.sleep(5)
    wait_status(path, ["InProgress"], "unisender_rate_no_header")
    delivery = deliveries(path)[0]
    assert terminal_results(delivery["id"]) == [], terminal_results(delivery["id"])
    campaign_status(path, "InProgress", "unisender_rate_no_header")
    print("PASS unisender_rate_no_header: InProgress, терминальной записи нет", flush=True)

    # Исключённый контакт: по нему ноль вызовов эмулятора.
    included = f"included-{uuid4().hex}@example.test"
    excluded = f"excluded-{uuid4().hex}@example.test"
    contacts, path = create_campaign("unisender_excluded_contact", [included, excluded], included=[0])
    start_and_wait(path, "unisender_excluded_contact", ["Sent"])
    assert all(entry["email"] != excluded for entry in emulator("GET", "/requests")["requests"])
    print("PASS unisender_excluded_contact: по исключённому контакту вызовов нет", flush=True)

    # Смена адреса после черновика: отправка по адресу из снимка.
    snapshot = f"snapshot-{uuid4().hex}@example.test"
    changed = f"changed-{uuid4().hex}@example.test"
    contacts, path = create_campaign("unisender_snapshot_address", [snapshot])
    request(api + "/contacts/" + contacts[0]["id"],
            {"channels": [{"channel": "email", "address": changed}]}, method="PATCH")
    start_and_wait(path, "unisender_snapshot_address", ["Sent"])
    delivery = deliveries(path)[0]
    assert delivery["recipientEmail"] == snapshot, delivery
    entries = emulator("GET", "/requests")["requests"]
    assert {"email": snapshot, "idempotence_key": delivery["id"]} in entries
    assert all(entry["email"] != changed for entry in entries)
    print("PASS unisender_snapshot_address: Sent по адресу из снимка", flush=True)

    # Потеря ответа и дубликат: первая попытка принята и разорвана, повтор в минутном окне даёт 1573,
    # терминальной записи нет; после сдвига виртуальных часов окна доставка завершается.
    _, path = create_campaign("unisender_lost_then_duplicate", ["lost@example.test"])
    wait_status(path, ["Waiting"], "unisender_lost_then_duplicate")
    request(path + "/start", {})
    wait_for(lambda: "TestOperatorTransportException" in worker_logs(), "unisender_lost: потеря ответа")
    wait_status(path, ["InProgress"], "unisender_lost_then_duplicate")
    delivery = deliveries(path)[0]
    # Закрепление 90 с: повтор приходит после recovery, виртуальные часы эмулятора ещё внутри минуты.
    wait_for(lambda: "UnisenderGoDuplicateException" in worker_logs(),
             "unisender_lost: дубликат 1573", timeout=180)
    wait_status(path, ["InProgress"], "unisender_lost_then_duplicate")
    assert terminal_results(delivery["id"]) == [], terminal_results(delivery["id"])
    attempts = [entry for entry in emulator("GET", "/requests")["requests"]
                if entry["idempotence_key"] == delivery["id"]]
    assert len(attempts) >= 2 and all(entry["email"] == "lost@example.test" for entry in attempts), attempts
    emulator("POST", "/control/advance", {"seconds": 60})
    wait_status(path, ["Sent"], "unisender_lost_then_duplicate", timeout=180)
    campaign_status(path, "Completed", "unisender_lost_then_duplicate")
    assert terminal_results(delivery["id"]) == ["2:AcceptedByProvider"], terminal_results(delivery["id"])
    print("PASS unisender_lost_then_duplicate: потеря -> 1573 -> Sent после окна", flush=True)


if __name__ == "__main__":
    main()
