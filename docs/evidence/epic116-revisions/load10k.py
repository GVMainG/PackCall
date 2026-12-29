# Нагрузочный прогон 10 000 контактов на docker-compose.test.yml (ветка 116-ui-revisions).
# Стенд packcall-10k, порты 0, эмуляторы email+telegram, профиль free (30 msg/s).
# Сид: scripts/performance/sql/seed.sql (email) + telegram-каналы SQL. Кампания через API.
import json
import subprocess
import sys
import time
import urllib.request
import urllib.error
from pathlib import Path

ROOT = Path(r"C:\Users\GV\source\repos\PackCall")
OUT = ROOT / "artifacts/verify-20261225"
PROJECT = "packcall-10k"
ENVFILE = OUT / "load10k.env"
COMPOSE = ["docker", "compose", "--env-file", str(ENVFILE), "-p", PROJECT,
           "-f", "docker-compose.test.yml"]
COUNT = 10000
EXPECTED_DELIVERIES = COUNT * 2  # email + telegram
POLL_TIMEOUT = 2400


def cmd(args, timeout=900, **kw):
    p = subprocess.run(args, cwd=ROOT, capture_output=True, text=True,
                       encoding="utf-8", errors="replace", timeout=timeout, **kw)
    if p.returncode:
        raise RuntimeError(f"command failed ({p.returncode}): {' '.join(args[:6])}\n{p.stderr[-2000:]}")
    return p.stdout


def api(method, path, body=None, base=None):
    data = json.dumps(body).encode("utf-8") if body is not None else None
    req = urllib.request.Request(base + path, data=data, method=method,
                                 headers={"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            raw = r.read().decode("utf-8")
            return r.status, json.loads(raw) if raw else None
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", errors="replace")
        try:
            return e.code, json.loads(raw)
        except ValueError:
            return e.code, raw


def main():
    report = {"project": PROJECT, "contacts": COUNT,
              "expected_deliveries": EXPECTED_DELIVERIES, "started": time.strftime("%Y-%m-%dT%H:%M:%S")}
    keep_stand = False
    try:
        print("compose up...", flush=True)
        cmd(COMPOSE + ["up", "-d", "--build", "--wait"], timeout=1200)
        addr = cmd(COMPOSE + ["port", "packcall.api", "8080"]).strip()
        base = "http://" + addr
        report["api"] = base
        print("api at", base, flush=True)

        deadline = time.monotonic() + 120
        while True:
            try:
                st, _ = api("GET", "/api/channels", base=base)
                if st == 200:
                    break
            except OSError:
                pass
            if time.monotonic() > deadline:
                raise RuntimeError("api not ready")
            time.sleep(2)

        print("seed email contacts...", flush=True)
        seed = (ROOT / "scripts/performance/sql/seed.sql").read_text(encoding="utf-8")
        cmd(["docker", "exec", "-i", PROJECT + "-packcall.db-1", "psql",
             "-U", "packcall", "-d", "packcall", "-v", "ON_ERROR_STOP=1",
             "-v", "count=" + str(COUNT)], input=seed, timeout=300)
        tg = ("INSERT INTO contact_channels (id, contact_id, channel, address) "
              "SELECT gen_random_uuid(), c.id, 'telegram', "
              "(100000000 + row_number() OVER (ORDER BY c.id))::text FROM contacts c;")
        cmd(["docker", "exec", "-i", PROJECT + "-packcall.db-1", "psql",
             "-U", "packcall", "-d", "packcall", "-v", "ON_ERROR_STOP=1", "-c", tg], timeout=300)
        n = cmd(["docker", "exec", PROJECT + "-packcall.db-1", "psql", "-U", "packcall",
                 "-d", "packcall", "-Atc", "SELECT count(*) FROM contact_channels"]).strip()
        assert int(n) == EXPECTED_DELIVERIES, f"channels seeded {n}"
        print("seeded channels:", n, flush=True)

        st, ops = api("GET", "/api/operators", base=base)
        assert st == 200, f"operators {st}"
        report["operators"] = ops
        email_op = next(o["name"] for o in ops
                        if o["channel"] == "email" and o["name"] == "EmailMockAgnosticHttp")

        body = {"name": "Нагрузка 10k", "messageText": "Нагрузочная рассылка 10 000 контактов.",
                "selection": "all", "channels": ["email", "telegram"],
                "operators": [{"channel": "email", "name": email_op}]}
        st, created = api("POST", "/api/campaigns", body, base=base)
        assert st in (200, 201), f"create {st}: {created}"
        cid = created["id"] if isinstance(created, dict) and "id" in created else created.get("campaign", {}).get("id")
        report["campaign_id"] = cid
        print("campaign", cid, flush=True)

        t0 = time.monotonic()
        st, started = api("POST", f"/api/campaigns/{cid}/start", {}, base=base)
        assert st in (200, 202), f"start {st}: {started}"
        print("started, polling...", flush=True)

        last = None
        while True:
            st, card = api("GET", f"/api/campaigns/{cid}", base=base)
            assert st == 200, f"card {st}"
            status = card["campaign"]["status"]
            d = card["deliveries"]
            f = card["formation"]
            line = (f"t={int(time.monotonic()-t0)}s status={status} "
                    f"total={d['total']} sent={d['sent']} failed={d['failed']} "
                    f"waiting={d['waiting']} inProgress={d['inProgress']}")
            if line != last:
                print(line, flush=True)
                last = line
            if status == "Completed":
                break
            if status == "Failed":
                raise RuntimeError(f"campaign Failed: {card}")
            if time.monotonic() - t0 > POLL_TIMEOUT:
                keep_stand = True
                raise RuntimeError(f"timeout {POLL_TIMEOUT}s, last: {line}")
            time.sleep(10)

        elapsed = time.monotonic() - t0
        report["elapsed_seconds"] = round(elapsed, 1)
        report["deliveries_per_second"] = round(EXPECTED_DELIVERIES / elapsed, 1)
        report["final"] = card
        assert int(f["selectedContactCount"]) == COUNT, f
        assert int(f["createdDeliveryCount"]) == EXPECTED_DELIVERIES, f
        assert int(f["skippedDeliveryCount"] or 0) == 0, f
        assert int(d["total"]) == EXPECTED_DELIVERIES, d
        assert int(d["sent"]) == EXPECTED_DELIVERIES, d
        assert int(d["failed"]) == 0, d
        assert int(d["waiting"]) == 0 and int(d["inProgress"]) == 0, d
        report["result"] = "PASS"
        print(f"PASS: {EXPECTED_DELIVERIES} deliveries sent in {elapsed:.0f}s", flush=True)
    except BaseException as e:
        report["result"] = "FAIL"
        report["error"] = str(e)
        keep_stand = True
        print("FAIL:", e, flush=True)
        raise
    finally:
        (OUT / "load10k.json").write_text(json.dumps(report, ensure_ascii=False, indent=1),
                                          encoding="utf-8")
        if not keep_stand:
            subprocess.run(COMPOSE + ["down", "--volumes"], cwd=ROOT,
                           capture_output=True, timeout=300)
            print("stand removed", flush=True)
        else:
            print("stand kept for inspection:", PROJECT, flush=True)


if __name__ == "__main__":
    sys.exit(main())
