"""Приёмка веб-панели PackCall (эпик 116).

Только изолированный test-стенд с эмуляторами; реальных отправок нет.
Уникальный Compose-проект с чистым томом; teardown удаляет стенд вместе с томом.
Браузер — системный Chrome или Edge (channel), headless; загрузка браузера не выполняется.
"""
import asyncio
import datetime
import json
import os
import pathlib
import re
import subprocess
import sys
import time
import urllib.error
import urllib.request
import uuid
from urllib.parse import urlsplit

sys.stdout.reconfigure(encoding="utf-8", errors="replace")

ROOT = pathlib.Path(__file__).resolve().parents[3]
HERE = ROOT / "tests/acceptance/ui"
RUN = HERE / ("run-" + datetime.datetime.now().strftime("%Y%m%d-%H%M%S"))
RUN.mkdir(parents=True)
# Драйверу браузера нужен доступный временный каталог; держим его внутри run-каталога.
TMP = RUN / "tmp"
TMP.mkdir()
os.environ["TEMP"] = str(TMP)
os.environ["TMP"] = str(TMP)
PROJECT = "packcall-ui-" + uuid.uuid4().hex[:8]
UUID_RE = re.compile(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")

ENV = dict(os.environ)
for key in list(ENV):
    if key.startswith(("PACKCALL_", "TEST_", "TELEGRAM_", "POSTGRES_")) or key in ("DOCKER_REGISTRY",):
        ENV.pop(key, None)
ENV_FILE = RUN / "acceptance.env"
ENV_FILE.write_text(
    "DOCKER_REGISTRY=" + PROJECT + "/\n"
    "POSTGRES_DB=packcall\nPOSTGRES_USER=packcall\nPOSTGRES_PASSWORD=packcall\n"
    "PACKCALL_ENVIRONMENT=test\nTEST_SIMULATE_ERRORS=true\n"
    "TEST_OPERATOR_URL=http://packcall.test-email-operator:8000\nTEST_OPERATOR_TIMEOUT_SECONDS=5\n",
    encoding="utf-8")

BASE = ["docker", "compose", "--env-file", str(ENV_FILE), "-p", PROJECT]
FILES = ["-f", "docker-compose.yml", "-f", "docker-compose.test.yml",
         "-f", "docker-compose.test-http.yml", "-f", "docker-compose.test-telegram.yml",
         "-f", "docker-compose.ui.yml"]

results = {"status": "running", "project": PROJECT, "run": str(RUN), "checks": {}}
failures = []
requests_log = []
state = {}


def save_results():
    (RUN / "results.json").write_text(json.dumps(results, ensure_ascii=False, indent=1), encoding="utf-8")


def cmd(args, check=True, timeout=240, env=None):
    try:
        r = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", errors="replace",
                           cwd=ROOT, env=env or ENV, timeout=timeout)
    except subprocess.TimeoutExpired as e:
        with (RUN / "commands.jsonl").open("a", encoding="utf-8") as f:
            f.write(json.dumps({"args": args, "timeout": timeout, "stdout": str(e.stdout), "stderr": str(e.stderr)}) + "\n")
        raise
    with (RUN / "commands.jsonl").open("a", encoding="utf-8") as f:
        f.write(json.dumps({"args": args, "exit": r.returncode, "stdout": r.stdout, "stderr": r.stderr}, ensure_ascii=False) + "\n")
    if check and r.returncode:
        raise RuntimeError(str(args) + ": " + (r.stderr or "")[-1500:] + (r.stdout or "")[-1500:])
    return r


def dc(*args, **kw):
    return cmd(BASE + FILES + list(args), **kw)


def git(*args):
    return subprocess.run(["git"] + list(args), capture_output=True, text=True, encoding="utf-8",
                          errors="replace", cwd=ROOT).stdout.strip()


save_results()
results["sha"] = git("rev-parse", "HEAD")
results["git_status"] = git("status", "--porcelain")
if results["git_status"]:
    results["git_diff_sha256"] = __import__("hashlib").sha256(git("diff", "HEAD").encode()).hexdigest()
save_results()

API = None
UI = None


def api_call(method, path, body=None):
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(API + "/api/" + path, data=data, method=method,
                                 headers={"Content-Type": "application/json"} if data else {})
    try:
        with urllib.request.urlopen(req, timeout=15) as r:
            raw = r.read().decode()
            return r.status, dict(r.headers), json.loads(raw) if raw else None
    except urllib.error.HTTPError as e:
        raw = e.read().decode()
        try:
            payload = json.loads(raw)
        except Exception:
            payload = raw
        return e.code, dict(e.headers), payload


def http_get(url, timeout=5):
    with urllib.request.urlopen(url, timeout=timeout) as r:
        return r.status, r.read().decode()


def wait_sync(fn, seconds=120, delay=0.5):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        try:
            value = fn()
            if value:
                return value
        except Exception:
            pass
        time.sleep(delay)
    raise AssertionError("bounded wait expired")


page = None


async def wait_text(selector, substring, timeout=25):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        loc = page.locator(selector).first
        if await loc.count() > 0:
            text = (await loc.text_content()) or ""
            if substring in text:
                return text
        await asyncio.sleep(0.2)
    raise AssertionError(selector + " does not contain " + repr(substring))


async def wait_selector(selector, timeout=25):
    await page.locator(selector).first.wait_for(state="visible", timeout=timeout * 1000)


async def goto(hash_path):
    await page.goto(UI + "/" + hash_path)
    await page.wait_for_load_state("domcontentloaded")


async def current_hash():
    return await page.evaluate("location.hash")


async def find_contact_checkbox(substr):
    back = page.locator("#contact-picker .pager-buttons button", has_text="Назад")
    while await back.count() and await back.is_enabled():
        await back.click()
        await asyncio.sleep(0.3)
    for _ in range(60):
        labels = page.locator("#contact-picker .pick")
        for i in range(await labels.count()):
            label = labels.nth(i)
            if substr in ((await label.text_content()) or ""):
                return label.locator("input")
        nxt = page.locator("#contact-picker .pager-buttons button", has_text="Вперёд")
        if await nxt.count() and await nxt.is_enabled():
            await nxt.click()
            await asyncio.sleep(0.4)
        else:
            break
    raise AssertionError("contact not found in picker: " + substr)


async def pick_contact(substr):
    box = await find_contact_checkbox(substr)
    if not await box.is_checked():
        await box.check()


async def set_pager_size(scope, size):
    await page.locator(scope + " .pager select").first.select_option(str(size))
    await asyncio.sleep(0.5)


async def wait_campaign_status(statuses, timeout=120):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        await page.click("#refresh-card")
        await asyncio.sleep(0.4)
        tag = ((await page.locator(".page-head .tag").first.text_content()) or "").strip()
        if tag in statuses:
            return tag
        await asyncio.sleep(1)
    raise AssertionError("campaign status not reached: " + str(statuses))


async def create_draft(name, text, channels, contacts_substr, operator=None, selection_all=False):
    await goto("#/campaigns/new")
    await wait_selector("#campaign-name")
    await page.fill("#campaign-name", name)
    await page.fill("#campaign-text", text)
    for ch in channels:
        await page.check("#channel-" + ch)
    if selection_all:
        await page.check("#selection-all")
    else:
        await set_pager_size("#contact-picker", 20)
        for substr in contacts_substr:
            await pick_contact(substr)
    if operator:
        await page.locator("#operators-details summary").click()
        await page.fill("#operator-email", operator)
    await page.click("#save-draft")
    await wait_text(".page-head h1", name)
    cid = UUID_RE.search(await current_hash()).group(0)
    return cid


async def check(name, fn):
    try:
        result = fn()
        if asyncio.iscoroutine(result):
            await result
        results["checks"][name] = "passed"
        print("PASS " + name, flush=True)
    except Exception as e:
        import traceback
        tb = traceback.format_exc()
        results["checks"][name] = "failed: " + repr(e) + "\n" + tb
        failures.append(name)
        print("FAIL " + name + " " + repr(e) + "\n" + tb, flush=True)
        try:
            await page.screenshot(path=str(RUN / (name + ".png")))
        except Exception:
            pass
    save_results()


EXPECTED_PAIRS = [
    ("GET", "/api/campaigns"),
    ("GET", "/api/campaigns/{id}"),
    ("GET", "/api/campaigns/{id}/deliveries"),
    ("GET", "/api/deliveries/{id}"),
    ("GET", "/api/channels"),
    ("GET", "/api/contacts"),
    ("GET", "/api/contacts/{id}"),
    ("POST", "/api/contacts"),
    ("PATCH", "/api/contacts/{id}"),
    ("POST", "/api/campaigns"),
    ("PATCH", "/api/campaigns/{id}"),
    ("POST", "/api/campaigns/{id}/start"),
    ("POST", "/api/campaigns/{id}/pause"),
    ("POST", "/api/campaigns/{id}/resume"),
    ("DELETE", "/api/campaigns/{id}"),
]


async def main():
    global API, UI, page
    from playwright.async_api import async_playwright

    # --- Конфигурации включения/отключения (E10-REQ-26/27, план Verification) ---
    def config_checks():
        with_ui = json.loads(dc("config", "--format", "json").stdout)
        assert "packcall.ui" in with_ui["services"]
        ui = with_ui["services"]["packcall.ui"]
        assert ui["networks"] == {"edge": None}
        assert ui["ports"][0]["host_ip"] == "127.0.0.1" and ui["ports"][0]["target"] == 80
        assert with_ui["services"]["packcall.api"]["networks"] == {"default": None, "edge": None}
        assert not ui.get("environment"), "панель не должна иметь предметных настроек"
        without = json.loads(cmd(BASE + FILES[:-2] + ["config", "--format", "json"]).stdout)
        assert "packcall.ui" not in without["services"]
        prod_env = dict(ENV, PACKCALL_ENVIRONMENT="prod", PACKCALL_UI_NETWORK="default")
        prod_files = ["-f", "docker-compose.yml", "-f", "docker-compose.prod.yml", "-f", "docker-compose.ui.yml"]
        prod = json.loads(cmd(BASE + prod_files + ["config", "--format", "json"], env=prod_env).stdout)
        assert prod["services"]["packcall.ui"]["networks"] == {"default": None}
        bad = cmd(BASE + prod_files + ["config"], env=dict(ENV, PACKCALL_ENVIRONMENT="prod"), check=False)
        assert bad.returncode != 0 and "edge" in bad.stderr
        assert with_ui["services"]["packcall.api"]["environment"]["PACKCALL_ENVIRONMENT"] == "test"
        assert "packcall.test-email-operator" in with_ui["services"] and "packcall.test-telegram" in with_ui["services"]
        results["stand_config"] = "test, эмуляторы email+telegram, simulate_errors=true"
    await check("S00-config", config_checks)

    dc("up", "-d", "--build", timeout=1200)
    api_addr = wait_sync(lambda: dc("port", "packcall.api", "8080").stdout.strip() or None)
    API = "http://" + api_addr
    wait_sync(lambda: api_call("GET", "contacts?pageSize=1")[0] == 200, seconds=180)
    ui_addr = wait_sync(lambda: dc("port", "packcall.ui", "80").stdout.strip() or None)
    UI = "http://" + ui_addr
    wait_sync(lambda: http_get(UI + "/")[0] == 200)
    results["api"] = API
    results["ui"] = UI
    save_results()

    pw = await async_playwright().start()
    browser = None
    for channel in ("chrome", "msedge"):
        try:
            browser = await pw.chromium.launch(channel=channel, headless=True)
            results["browser_channel"] = channel
            break
        except Exception:
            continue
    assert browser, "системный Chrome/Edge не найден"
    results["browser_version"] = browser.version
    context = await browser.new_context(viewport={"width": 1280, "height": 900}, color_scheme="light")
    page = await context.new_page()
    page.on("request", lambda req: requests_log.append(
        {"method": req.method, "url": req.url, "post_data": req.post_data}))

    try:
        # --- S01 трассирующий путь и точность прокси (E10-REQ-02, E10-REQ-29) ---
        async def s01():
            await goto("#/campaigns")
            await wait_selector("#campaigns-empty")
            assert any(r["method"] == "GET" and urlsplit(r["url"]).path == "/api/campaigns" for r in requests_log)
            proxy = await page.evaluate("""async () => {
                const r = await fetch('/api/contacts?pageNumber=1&pageSize=1');
                return {status: r.status, type: r.headers.get('content-type'), body: await r.text()};
            }""")
            status, headers, body = api_call("GET", "contacts?pageNumber=1&pageSize=1")
            assert proxy["status"] == status == 200
            assert "application/json" in proxy["type"] and "application/json" in headers.get("Content-Type", "")
            assert json.loads(proxy["body"]) == body
            created = await page.evaluate("""async () => {
                const r = await fetch('/api/contacts', {method: 'POST', headers: {'Content-Type': 'application/json'},
                    body: JSON.stringify({channels: [{channel: 'email', address: 'proxy-check@example.test'}]})});
                return {status: r.status, location: r.headers.get('Location'), body: await r.text()};
            }""")
            assert created["status"] == 201 and created["location"]
            loc_status, _, loc_body = api_call("GET", created["location"].split("/api/", 1)[1])
            assert loc_status == 200 and loc_body["id"] == json.loads(created["body"])["id"]
            missing = await page.evaluate("""async () => {
                const r = await fetch('/api/campaigns/00000000-0000-0000-0000-000000000000');
                return {status: r.status, type: r.headers.get('content-type'), body: await r.text()};
            }""")
            assert missing["status"] == 404 and "problem+json" in missing["type"]
            assert "<html" not in missing["body"].lower()
        await check("S01-tracing-proxy", s01)

        # --- S02 контакты: создание, список, пагинация, карточка (E10-REQ-08…11) ---
        async def s02():
            await goto("#/contacts")
            await wait_selector("#new-contact")
            await page.click("#new-contact")
            await wait_selector("#contact-name")
            await page.fill("#contact-name", "Вера Ким")
            await page.fill("#contact-channel-email", "vera-ui@example.test")
            await page.fill("#contact-channel-telegram", "-100014")
            await page.click("#save-contact")
            await wait_text("#notice", "Контакт создан")
            assert await page.locator("#contact-name").get_attribute("readonly") is not None
            assert await page.input_value("#contact-channel-telegram") == "-100014"
            await goto("#/contacts/new")
            await wait_selector("#contact-name")
            await page.fill("#contact-name", "Марк Леонов")
            await page.fill("#contact-channel-email", "mark-ui@example.test")
            await page.click("#save-contact")
            await wait_text("#notice", "Контакт создан")
            await goto("#/contacts")
            await wait_selector("#contacts-list")
            await set_pager_size("main", 1)
            await wait_text(".pager", "Страница 1 из")
            assert await page.locator(".pager-buttons button", has_text="Вперёд").is_enabled()
            await page.locator(".pager-buttons button", has_text="Вперёд").click()
            await wait_text(".pager", "Страница 2 из")
            text = await page.locator("#contacts-list").text_content()
            assert "example.test" in text
            await page.locator(".pager-buttons button", has_text="Назад").click()
            await wait_text(".pager", "Страница 1 из")
            await set_pager_size("main", 20)
            await page.locator("#contacts-list a", has_text="Вера Ким").first.click()
            await wait_selector("#contact-channel-email")
            assert await page.input_value("#contact-channel-email") == "vera-ui@example.test"
            assert any(r["method"] == "GET" and re.search(r"/api/contacts/[0-9a-f-]+$", urlsplit(r["url"]).path)
                       for r in requests_log)
        await check("S02-contacts", s02)

        # --- S03 черновик: выборка между страницами, неоднозначный маршрут (E10-REQ-14…16) ---
        async def s03():
            await goto("#/campaigns/new")
            await wait_selector("#campaign-name")
            await page.fill("#campaign-name", "Смешанная рассылка")
            await page.fill("#campaign-text", "Проверка панели 116")
            await page.check("#channel-email")
            await page.check("#channel-telegram")
            await set_pager_size("#contact-picker", 1)
            await pick_contact("vera-ui@example.test")
            await pick_contact("mark-ui@example.test")
            await wait_text("#picked-count", "Выбрано контактов: 2")
            box = await find_contact_checkbox("vera-ui@example.test")
            assert await box.is_checked(), "отметка не сохранилась при смене страницы"
            await page.click("#save-draft")
            await wait_selector("#operators-details .field-error")
            hint = await page.locator("#operators-details .field-error").text_content()
            assert "EmailMockAgnostic" in hint
            assert await page.locator("#operators-details").get_attribute("open") is not None
            assert await page.input_value("#campaign-name") == "Смешанная рассылка"
            await page.fill("#operator-email", "EmailMockAgnostic")
            await page.click("#save-draft")
            await wait_text(".page-head h1", "Смешанная рассылка")
            state["mixed"] = UUID_RE.search(await current_hash()).group(0)
            await wait_text(".page-head .tag", "Черновик")
            facts = await page.locator(".facts").first.text_content()
            assert "2" in facts and "3" in facts and "1" in facts
            rows = await page.locator(".facts div").all_text_contents()
            assert any("Контакты" in r and "2" in r for r in rows)
            assert any("Создано отправок" in r and "3" in r for r in rows)
            assert any("Пропущено пар" in r and "1" in r for r in rows)
            assert any("email, telegram" in r for r in rows)
            assert not any(r["method"] == "POST" and urlsplit(r["url"]).path.endswith("/start") for r in requests_log)
        await check("S03-draft-selection", s03)

        # --- S05a правки черновика: частичный PATCH и валидация 400 (E10-REQ-17/18) ---
        async def s05a():
            await goto("#/campaigns/" + state["mixed"] + "/edit")
            await wait_selector("#campaign-name")
            await page.fill("#campaign-text", "Изменённый текст 116")
            await page.click("#save-draft")
            await wait_text(".page-head h1", "Смешанная рассылка")
            patch = [r for r in requests_log if r["method"] == "PATCH"
                     and urlsplit(r["url"]).path == "/api/campaigns/" + state["mixed"]]
            assert patch and set(json.loads(patch[-1]["post_data"]).keys()) == {"messageText"}
            await goto("#/campaigns/" + state["mixed"] + "/edit")
            await wait_selector("#campaign-name")
            await page.fill("#campaign-name", "Смешанная рассылка v2")
            await page.click("#save-draft")
            await wait_text(".page-head h1", "Смешанная рассылка v2")
            patch = [r for r in requests_log if r["method"] == "PATCH"
                     and urlsplit(r["url"]).path == "/api/campaigns/" + state["mixed"]]
            assert set(json.loads(patch[-1]["post_data"]).keys()) == {"name"}
            await goto("#/campaigns/" + state["mixed"] + "/edit")
            await wait_selector("#campaign-name")
            await page.fill("#campaign-text", "а" * 4097)
            await page.click("#save-draft")
            await wait_selector("#campaign-text ~ .field-error")
            assert len(await page.input_value("#campaign-text")) == 4097
            await page.fill("#campaign-text", "Итоговый текст 116")
            await page.click("#save-draft")
            await wait_text(".page-head h1", "Смешанная рассылка v2")
        await check("S05a-draft-edit", s05a)

        # --- S04 замена адреса и снимок доставки (E10-REQ-12) ---
        async def s04():
            await goto("#/contacts")
            await wait_selector("#contacts-list")
            await set_pager_size("main", 20)
            await page.locator("#contacts-list a", has_text="Вера Ким").first.click()
            await wait_selector("#contact-channel-email")
            await page.fill("#contact-channel-email", "vera2-ui@example.test")
            await page.click("#save-contact")
            await wait_selector("dialog[open]")
            dialog_text = await page.locator("dialog").text_content()
            assert "vera-ui@example.test" in dialog_text and "прежние" in dialog_text
            await page.click("#dialog-confirm")
            await wait_text("#notice", "Адреса заменены")
            assert await page.input_value("#contact-channel-telegram") == "-100014"
            await goto("#/campaigns/" + state["mixed"])
            await wait_text(".page-head h1", "Смешанная рассылка v2")
            await page.locator("#deliveries-details summary").click()
            await wait_selector("#deliveries-details .rows")
            await set_pager_size("#deliveries-details", 20)
            rows = await page.locator("#deliveries-details .rows").text_content()
            assert "vera-ui@example.test" in rows, "снимок адреса не сохранился"
            assert "-100014" in rows
        await check("S04-snapshot", s04)

        # --- S06 запуск через UI, счётчики, детали отправки (E10-REQ-04…06, 20) ---
        async def s06():
            await goto("#/campaigns/" + state["mixed"])
            await wait_text(".page-head .tag", "Черновик")
            await page.click("#start-campaign")
            await wait_selector("dialog[open]")
            lines = await page.locator(".dialog-line").all_text_contents()
            joined = " ".join(lines)
            assert "Смешанная рассылка v2" in joined and "email, telegram" in joined
            assert "Контактов: 2" in joined and "Отправок всего: 3" in joined
            await page.locator("dialog button", has_text="Отмена").click()
            await asyncio.sleep(0.5)
            assert not any(r["method"] == "POST" and urlsplit(r["url"]).path.endswith("/start") for r in requests_log)
            await page.click("#start-campaign")
            await wait_selector("dialog[open]")
            await page.click("#dialog-confirm")
            await wait_text("#notice", "Сервер подтвердил состояние")
            await wait_campaign_status({"Завершена"})
            stats = await page.locator(".stats").text_content()
            assert "Всего" in stats and "Принято оператором" in stats
            values = await page.locator(".stats strong").all_text_contents()
            total, waiting, in_progress, sent, failed = [int(v) for v in values]
            assert total == 3 and waiting == 0 and in_progress == 0 and sent + failed == 3
            assert await page.locator(".bar").count() == 1
            if await page.locator("#deliveries-details").get_attribute("open") is None:
                await page.locator("#deliveries-details summary").click()
            await wait_selector("#deliveries-details .rows")
            await page.locator("#deliveries-details .rows a").first.click()
            await wait_text(".facts", "Идентификатор")
            detail = await page.locator(".facts").first.text_content()
            assert "Кампания" in detail and "Контакт" in detail
            assert "Создана" in detail and "Завершена" in detail
            await page.locator("details summary", has_text="Технические поля").click()
            tech = await page.locator("details .facts").text_content()
            assert "Worker" in tech and "Захват до" in tech
            did = UUID_RE.search(await current_hash()).group(0)
            assert any(r["method"] == "GET" and urlsplit(r["url"]).path == "/api/deliveries/" + did for r in requests_log)
        await check("S06-start-delivery", s06)

        # --- S05b конфликт правки 409 (E10-REQ-19) ---
        async def s05b():
            d2 = await create_draft("Конфликтный черновик", "Текст D2", ["email"],
                                    ["mark-ui@example.test"], operator="EmailMockAgnostic")
            state["d2"] = d2
            await goto("#/campaigns/" + d2 + "/edit")
            await wait_selector("#campaign-name")
            await page.fill("#campaign-text", "Несохранённый текст 116")
            status, _, _ = api_call("POST", "campaigns/" + d2 + "/start", {})
            assert status == 200
            await page.click("#save-draft")
            await wait_selector("#unsaved-text")
            assert "Несохранённый текст 116" in await page.input_value("#unsaved-text")
            await wait_campaign_status({"Завершена"})
        await check("S05b-edit-conflict", s05b)

        # --- S07 Sent/Failed на email с simulate_errors (E10-REQ-04) ---
        async def s07():
            for i in range(100):
                status, _, _ = api_call("POST", "contacts",
                                        {"channels": [{"channel": "email", "address": f"bulk-{i}-ui@example.test"}]})
                assert status == 201
            attempts = 0
            failed_seen = False
            while attempts < 5 and not failed_seen:
                attempts += 1
                cid = await create_draft("Вероятностный отказ " + str(attempts), "Текст отказа", ["email"],
                                         [], operator="EmailMockAgnostic", selection_all=True)
                await page.click("#start-campaign")
                await wait_selector("dialog[open]")
                await page.click("#dialog-confirm")
                await wait_campaign_status({"Завершена"}, timeout=240)
                values = [int(v) for v in await page.locator(".stats strong").all_text_contents()]
                if values[4] >= 1:
                    failed_seen = True
                    state["failed_campaign"] = cid
                    await page.locator("#deliveries-details summary").click()
                    await wait_selector("#deliveries-details .rows")
                    await set_pager_size("#deliveries-details", 100)
                    found = False
                    for _ in range(10):
                        rows = page.locator("#deliveries-details .rows li")
                        for i in range(await rows.count()):
                            if "Ошибка" in ((await rows.nth(i).text_content()) or ""):
                                await rows.nth(i).locator("a").click()
                                found = True
                                break
                        if found:
                            break
                        nxt = page.locator("#deliveries-details .pager-buttons button", has_text="Вперёд")
                        if await nxt.count() and await nxt.is_enabled():
                            await nxt.click()
                            await asyncio.sleep(0.5)
                        else:
                            break
                    assert found, "Failed-строка не найдена в списке"
                    await wait_text(".facts", "Ошибка")
            results["failed_attempts"] = attempts
            assert failed_seen, "Failed не получен за ограниченное число попыток"
        await check("S07-sent-failed", s07)

        # --- S08 длинная кампания: пауза/продолжение/удаление-409 (E10-REQ-21…24) ---
        async def s08():
            await goto("#/contacts/new")
            await wait_selector("#contact-name")
            await page.fill("#contact-name", "Длинный чат")
            await page.fill("#contact-channel-telegram", "900001")
            await page.click("#save-contact")
            await wait_text("#notice", "Контакт создан")
            cid = await create_draft("Длинная рассылка", "Текст длинной рассылки", ["telegram"], ["900001"])
            state["long"] = cid
            await page.click("#start-campaign")
            await wait_selector("dialog[open]")
            await page.click("#dialog-confirm")
            await wait_campaign_status({"Идёт отправка"})
            await asyncio.sleep(5)
            await page.click("#refresh-card")
            await wait_text(".page-head .tag", "Идёт отправка")
            await page.click("#pause-campaign")
            await wait_selector("dialog[open]")
            assert "Начатые отправки могут завершиться" in await page.locator("dialog").text_content()
            await page.click("#dialog-confirm")
            await wait_text("#notice", "Сервер подтвердил состояние")
            await wait_campaign_status({"На паузе"})
            await page.click("#resume-campaign")
            await wait_selector("dialog[open]")
            assert "Осталось отправок" in await page.locator("dialog").text_content()
            await page.click("#dialog-confirm")
            await wait_campaign_status({"Идёт отправка"})
            # Удаление InProgress невозможно: матрица скрывает кнопку, сервер отвечает 409.
            # Проверяем отказ через гонку: диалог открыт на черновике, запуск выполняется из раннера.
            status, _, _ = api_call("DELETE", "campaigns/" + cid)
            assert status == 409
            d5 = await create_draft("Удаляемая длинная", "Текст D5", ["telegram"], ["900001"])
            state["d5"] = d5
            await goto("#/campaigns/" + d5)
            await wait_text(".page-head .tag", "Черновик")
            await page.click("#delete-campaign")
            await wait_selector("dialog[open]")
            status, _, _ = api_call("POST", "campaigns/" + d5 + "/start", {})
            assert status == 200
            await page.click("#dialog-confirm")
            await wait_selector(".notice.error")
            await wait_campaign_status({"Идёт отправка"})
        await check("S08-pause-resume", s08)

        # --- S09 удаление 204 и возврат на существующую страницу (E10-REQ-23) ---
        async def s09():
            await goto("#/campaigns/" + state["mixed"])
            await wait_text(".page-head .tag", "Завершена")
            await page.click("#delete-campaign")
            await wait_selector("dialog[open]")
            assert "Смешанная рассылка v2" in await page.locator("dialog").text_content()
            await page.click("#dialog-confirm")
            await wait_text("#notice", "Кампания удалена")
            await wait_selector("#campaigns-list")
            d3 = await create_draft("Страничный черновик", "Текст D3", ["email"],
                                    ["mark-ui@example.test"], operator="EmailMockAgnostic")
            state["d3"] = d3
            await goto("#/campaigns")
            await wait_selector("#campaigns-list")
            await set_pager_size("main", 1)
            for _ in range(30):
                if "Страничный черновик" in ((await page.locator("#campaigns-list").text_content()) or ""):
                    break
                nxt = page.locator(".pager-buttons button", has_text="Вперёд")
                if await nxt.count() and await nxt.is_enabled():
                    await nxt.click()
                    await asyncio.sleep(0.4)
                else:
                    raise AssertionError("страница с D3 не найдена")
            last_page = await page.locator(".pager").text_content()
            await page.locator("#campaigns-list a").first.click()
            await wait_selector("#delete-campaign")
            await page.click("#delete-campaign")
            await wait_selector("dialog[open]")
            await page.click("#dialog-confirm")
            await wait_text("#notice", "Кампания удалена")
            await wait_selector("#campaigns-list")
            pager = await page.locator(".pager").text_content()
            assert "Страница" in pager
            assert await page.locator("#campaigns-list li").count() >= 1
            results["page_clamp"] = {"before": last_page, "after": pager}
        await check("S09-delete-clamp", s09)

        # --- S10 сбои: 404, обрыв чтения, обрыв записи, двойное нажатие, запоздалый ответ ---
        async def s10():
            await goto("#/campaigns/" + str(uuid.uuid4()))
            await wait_text(".error-block", "Кампания не найдена")
            await goto("#/deliveries/" + str(uuid.uuid4()))
            await wait_text(".error-block", "Отправка не найдена")
            await goto("#/campaigns")
            await wait_selector("#campaigns-list")
            await set_pager_size("main", 20)
            await page.route(re.compile(r"/api/campaigns\?"), lambda route: route.abort())
            await set_pager_size("main", 5)
            await wait_selector(".error-block")
            assert await page.locator("#campaigns-list li").count() >= 1, "прежние данные подменены пустым списком"
            assert await page.locator("#campaigns-empty").count() == 0
            await page.unroute(re.compile(r"/api/campaigns\?"))
            await page.locator(".error-block button", has_text="Повторить чтение").click()
            await wait_selector("#campaigns-list")
            assert await page.locator(".error-block").count() == 0
            # Обрыв записи + двойное нажатие: черновик D4 остаётся черновиком.
            d4 = await create_draft("Черновик обрыва", "Текст D4", ["email"],
                                    ["mark-ui@example.test"], operator="EmailMockAgnostic")
            state["d4"] = d4
            await goto("#/campaigns/" + d4)
            await wait_text(".page-head .tag", "Черновик")
            start_calls = []

            async def slow_abort(route):
                start_calls.append(route.request.url)
                await asyncio.sleep(1.0)
                await route.abort()
            await page.route(re.compile(r"/api/campaigns/.+/start"), slow_abort)
            await page.click("#start-campaign")
            await wait_selector("dialog[open]")
            await page.locator("#dialog-confirm").dispatch_event("click")
            await page.locator("#dialog-confirm").dispatch_event("click")
            await wait_text("#notice", "Результат неизвестен")
            await asyncio.sleep(2)
            assert len(start_calls) == 1, "автоповтор или дубль записи"
            await page.unroute(re.compile(r"/api/campaigns/.+/start"))
            await page.click("#refresh-card")
            await wait_text(".page-head .tag", "Черновик")
            # Запоздалый ответ не заменяет более новую карточку.
            async def delayed(route):
                await asyncio.sleep(1.5)
                await route.continue_()
            await page.route("**/api/campaigns/" + d4, delayed)
            await goto("#/campaigns/" + d4)
            await goto("#/campaigns/" + state["d2"])
            await wait_text(".page-head h1", "Конфликтный черновик")
            await asyncio.sleep(2.5)
            assert "Конфликтный черновик" in await page.locator(".page-head h1").text_content()
            await page.unroute("**/api/campaigns/" + d4)
        await check("S10-failures", s10)

        # --- S11 клавиатура, ширины, темы (INV-4, E10-REQ-28) ---
        async def s11():
            async def no_hscroll():
                assert await page.evaluate(
                    "document.documentElement.scrollWidth <= document.documentElement.clientWidth"), "горизонтальная прокрутка"

            async def tab_reaches(ids):
                await page.evaluate("document.activeElement && document.activeElement.blur()")
                seen = set()
                for _ in range(90):
                    await page.keyboard.press("Tab")
                    active = await page.evaluate("document.activeElement ? document.activeElement.id : ''")
                    seen.add(active)
                    if all(i in seen for i in ids):
                        return
                raise AssertionError("клавиатура не достигает: " + str(set(ids) - seen))

            for width in (375, 1280):
                for scheme in ("light", "dark"):
                    await page.set_viewport_size({"width": width, "height": 900})
                    await page.emulate_media(color_scheme=scheme)
                    await goto("#/campaigns")
                    await wait_selector("#campaigns-list, #campaigns-empty")
                    await no_hscroll()
                    await tab_reaches(["nav-campaigns", "nav-contacts", "new-campaign"])
                    await goto("#/campaigns/" + state["d2"])
                    await wait_selector("#refresh-card")
                    await no_hscroll()
                    await goto("#/contacts")
                    await wait_selector("#contacts-list")
                    await no_hscroll()
                    await goto("#/contacts/new")
                    await wait_selector("#contact-name")
                    await no_hscroll()
                    await tab_reaches(["contact-name", "contact-channel-email", "contact-channel-telegram", "save-contact"])
                    await goto("#/campaigns/new")
                    await wait_selector("#campaign-name")
                    await wait_selector("#channel-email")
                    await no_hscroll()
                    await tab_reaches(["campaign-name", "campaign-text", "channel-email", "channel-telegram",
                                       "selection-manual", "save-draft"])
                    # Радиогруппа: второй режим достигается стрелками, а не Tab (нативное поведение).
                    await page.locator("#selection-manual").focus()
                    await page.keyboard.press("ArrowDown")
                    assert await page.evaluate("document.activeElement.id") == "selection-all"
                    assert await page.locator("#selection-all").is_checked()
                    await page.keyboard.press("ArrowUp")
                    await page.fill("#campaign-name", "Тема 116")
                    await page.fill("#campaign-text", "Текст темы")
                    await page.emulate_media(color_scheme="dark" if scheme == "light" else "light")
                    assert await page.input_value("#campaign-name") == "Тема 116"
                    assert await page.input_value("#campaign-text") == "Текст темы"
                    await page.emulate_media(color_scheme=scheme)
            await page.set_viewport_size({"width": 1280, "height": 900})
            await page.emulate_media(color_scheme="light")
            await goto("#/campaigns/" + state["d4"])
            await wait_selector("#start-campaign")
            await page.locator("#start-campaign").focus()
            await page.keyboard.press("Enter")
            await wait_selector("dialog[open]")
            await page.keyboard.press("Escape")
            await asyncio.sleep(0.3)
            assert await page.evaluate("document.activeElement.id") == "start-campaign"
            await goto("#/campaigns")
            await wait_selector("#new-campaign")
            await page.locator("#new-campaign").focus()
            await page.keyboard.press("Enter")
            await wait_selector("#campaign-name")
        await check("S11-keyboard-themes", s11)

        # Браузер закрываем до проверки остановки: открытые keep-alive соединения
        # удерживают проброс порта Docker Desktop, а повторный старт меняет эфемерный порт.
        await context.close()
        await browser.close()

        # --- S12 остановка панели закрывает только порт UI (E10-REQ-27) ---
        async def s12():
            dc("stop", "packcall.ui")
            def ui_down():
                try:
                    http_get(UI + "/", timeout=2)
                    return False
                except Exception:
                    return True
            wait_sync(ui_down, seconds=30)
            assert api_call("GET", "contacts?pageSize=1")[0] == 200
            dc("up", "-d", "--no-deps", "packcall.ui")
            new_addr = wait_sync(lambda: dc("port", "packcall.ui", "80").stdout.strip() or None)
            wait_sync(lambda: http_get("http://" + new_addr + "/")[0] == 200, seconds=60)
            results["ui_after_restart"] = "http://" + new_addr
        await check("S12-stop-ui", s12)

        # --- S13 OKR-1: 15 пар, отсутствие recipients/БД/реальных отправок ---
        async def s13():
            ui_netloc = urlsplit(UI).netloc
            pairs = set()
            external = []
            for r in requests_log:
                u = urlsplit(r["url"])
                if u.netloc != ui_netloc:
                    external.append(r["url"])
                    continue
                if not u.path.startswith("/api/"):
                    continue
                pairs.add((r["method"], UUID_RE.sub("{id}", u.path)))
            missing = [p for p in EXPECTED_PAIRS if p not in pairs]
            recipients = [r["url"] for r in requests_log if "/api/recipients" in r["url"]]
            results["okr1"] = {"expected": len(EXPECTED_PAIRS), "matched": len(EXPECTED_PAIRS) - len(missing),
                               "missing": [list(p) for p in missing],
                               "pairs": sorted(list(p) for p in pairs),
                               "external_requests": external, "recipients_requests": recipients}
            assert not missing, "не сопоставлены пары: " + str(missing)
            assert not recipients, "запросы к /api/recipients"
            assert not external, "внешние запросы браузера: " + str(external)
            assert results["stand_config"].startswith("test")
        await check("S13-okr1", s13)
    finally:
        try:
            await context.close()
            await browser.close()
        except Exception:
            pass
        await pw.stop()
        try:
            dc("down", "--volumes", timeout=300, check=False)
        except Exception as e:
            results["teardown_error"] = repr(e)

    results["status"] = "passed" if not failures else "failed"
    results["failures"] = failures
    save_results()
    print(results["status"].upper() + " " + str(RUN), flush=True)
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(asyncio.run(main()))
