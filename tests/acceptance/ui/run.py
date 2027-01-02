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
    "TEST_SIMULATE_ERRORS=true\n"
    "PACKCALL_API_PORT=0\nPACKCALL_UI_PORT=0\n",
    encoding="utf-8")

BASE = ["docker", "compose", "--env-file", str(ENV_FILE), "-p", PROJECT]
FILES = ["-f", "docker-compose.test.yml"]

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
        await page.select_option("#operator-email", operator)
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
        assert set(with_ui["services"]) == {"packcall.api", "packcall.worker", "packcall.migrator", "packcall.db",
                                            "packcall.test-email-operator", "packcall.test-telegram", "packcall.ui"}
        ui = with_ui["services"]["packcall.ui"]
        assert ui["networks"] == {"edge": None}
        assert ui["ports"][0]["host_ip"] == "127.0.0.1" and ui["ports"][0]["target"] == 80
        assert ui["ports"][0]["published"] == "0", "проект прогона использует случайный свободный порт"
        assert with_ui["services"]["packcall.api"]["networks"] == {"default": None, "edge": None}
        assert with_ui["services"]["packcall.api"]["ports"][0]["host_ip"] == "127.0.0.1"
        assert with_ui["services"]["packcall.api"]["ports"][0]["target"] == 8080
        assert with_ui["services"]["packcall.api"]["ports"][0]["published"] == "0"
        assert not ui.get("environment"), "панель не должна иметь предметных настроек"
        assert with_ui["networks"]["default"]["internal"] is True
        assert with_ui["networks"]["edge"].get("internal", False) is False
        # Стабильные порты по умолчанию: отдельный env-файл без PACKCALL_API_PORT/PACKCALL_UI_PORT.
        stable_file = RUN / "stable.env"
        stable_file.write_text(
            "DOCKER_REGISTRY=" + PROJECT + "/\n"
            "POSTGRES_DB=packcall\nPOSTGRES_USER=packcall\nPOSTGRES_PASSWORD=packcall\n"
            "TEST_SIMULATE_ERRORS=true\n", encoding="utf-8")
        stable = json.loads(cmd(["docker", "compose", "--env-file", str(stable_file), "-p", PROJECT]
                                + FILES + ["config", "--format", "json"]).stdout)
        assert stable["services"]["packcall.api"]["ports"][0]["published"] == "8080"
        assert stable["services"]["packcall.ui"]["ports"][0]["published"] == "8081"
        # prod-вариант: 5 сервисов, панель на default, Telegram выключен, сеть не internal.
        prod = json.loads(cmd(BASE + ["-f", "docker-compose.prod.yml", "config", "--format", "json"]).stdout)
        assert set(prod["services"]) == {"packcall.api", "packcall.worker", "packcall.migrator", "packcall.db", "packcall.ui"}
        assert prod["services"]["packcall.ui"]["networks"] == {"default": None}
        assert prod["services"]["packcall.api"]["environment"]["Operators__telegram__telegram-bot__Enabled"] == "false"
        assert prod["networks"]["default"].get("internal", False) is False
        # prod без POSTGRES_PASSWORD: обязательная интерполяция отказывает.
        no_password = RUN / "no-password.env"
        no_password.write_text("DOCKER_REGISTRY=" + PROJECT + "/\n", encoding="utf-8")
        bad = cmd(["docker", "compose", "--env-file", str(no_password), "-p", PROJECT,
                   "-f", "docker-compose.prod.yml", "config"], check=False)
        assert bad.returncode != 0 and "POSTGRES_PASSWORD" in bad.stderr
        assert with_ui["services"]["packcall.api"]["environment"]["PACKCALL_ENVIRONMENT"] == "test"
        assert "packcall.test-email-operator" in with_ui["services"] and "packcall.test-telegram" in with_ui["services"]
        results["stand_config"] = "test, эмуляторы email+telegram, simulate_errors=true"
    await check("S00-config", config_checks)

    pw = browser = context = None
    try:
        # Подъём стенда и запуск браузера внутри try: любой отказ после создания
        # проекта обязан удалить стенд с томом в finally.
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
            # Листбоксы предлагают «Авто» и включённые операторы канала из GET /api/operators (M2, INV-1/INV-2).
            await page.locator("#operators-details summary").click()
            catalog = api_call("GET", "operators")[2]
            for ch in ("email", "telegram"):
                options = await page.locator("#operator-" + ch + " option").evaluate_all(
                    "els => els.map(e => e.value)")
                assert options == [""] + [p["name"] for p in catalog if p["channel"] == ch], (ch, options, catalog)
            assert (await page.locator("#operator-email option").first.text_content()) == "Авто"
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
            await page.select_option("#operator-email", "EmailMockAgnostic")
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
            status, _, snapshot = api_call("GET", "campaigns/" + state["mixed"] + "/deliveries?pageSize=20")
            assert status == 200
            addresses = {item["recipientEmail"] for item in snapshot["items"]}
            assert "vera-ui@example.test" in addresses and "-100014" in addresses
            assert "vera2-ui@example.test" not in addresses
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
            total, waiting, in_progress, sent, failed, unknown, cancelled = [int(v) for v in values]
            assert total == 3 and waiting == 0 and in_progress == 0 and sent + failed == 3
            assert unknown == 0 and cancelled == 0
            await wait_text("#delivery-progress", "100%")
            await wait_selector("#confirmed-reach")
            status, _, items = api_call("GET", "campaigns/" + state["mixed"] + "/deliveries?pageSize=20")
            assert status == 200
            did = items["items"][0]["id"]
            status, _, detail = api_call("GET", "deliveries/" + did)
            assert status == 200 and detail["id"] == did and detail["campaignId"] == state["mixed"]
            assert {"recipientId", "recipientEmail", "workerId", "lockExpiresAt"} <= detail.keys()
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
                    status, _, items = api_call("GET", "campaigns/" + cid + "/deliveries?pageSize=100")
                    assert status == 200
                    failures = [item["id"] for item in items["items"] if item["status"] == "Failed"]
                    if failures:
                        status, _, detail = api_call("GET", "deliveries/" + failures[0])
                        assert status == 200 and detail["status"] == "Failed"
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
            # Причина 409 из ответа сервера (Title ProblemDetails), а не текст исключения.
            await wait_text("#notice", "Операция недоступна в текущем состоянии")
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
            assert api_call("GET", "deliveries/" + str(uuid.uuid4()))[0] == 404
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
                    active = await page.evaluate("""(() => {
                        const el = document.activeElement;
                        if (!el) return '';
                        if (el.id) return el.id;
                        return el.tagName + '|' + (el.getAttribute('href') || (el.textContent || '').trim().slice(0, 40));
                    })()""")
                    seen.add(active)
                    def matched(req):
                        if req.endswith("*"):
                            return any(s.startswith(req[:-1]) for s in seen)
                        return req in seen
                    if all(matched(i) for i in ids):
                        return
                raise AssertionError("клавиатура не достигает: " + str([i for i in ids if not matched(i)]))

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
                    # INV-4: листбокс оператора досягаем клавиатурой, выбор меняется стрелками.
                    await page.check("#channel-email")
                    await page.locator("#operators-details summary").click()
                    await tab_reaches(["operator-email"])
                    await page.locator("#operator-email").focus()
                    await page.keyboard.press("ArrowDown")
                    assert await page.input_value("#operator-email") == "EmailMockAgnostic"
                    await page.select_option("#operator-email", "")
                    await page.uncheck("#channel-email")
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
            # INV-4: пагинация, удаление, pause/resume и кнопки диалога.
            await goto("#/campaigns")
            await wait_selector("#campaigns-list")
            await set_pager_size("main", 1)
            await page.locator(".pager-buttons button", has_text="Вперёд").click()
            await asyncio.sleep(0.4)
            await tab_reaches(["new-campaign", "BUTTON|Назад", "BUTTON|Вперёд"])
            await goto("#/campaigns/" + state["d2"])
            await wait_selector("#refresh-card")
            await tab_reaches(["refresh-card", "delete-campaign"])
            await goto("#/campaigns/" + state["long"])
            await wait_text(".page-head .tag", "Идёт отправка")
            await tab_reaches(["refresh-card", "pause-campaign"])
            await page.locator("#pause-campaign").focus()
            await page.keyboard.press("Enter")
            await wait_selector("dialog[open]")
            await tab_reaches(["dialog-confirm", "BUTTON|Отмена"])
            await page.keyboard.press("Escape")
            # Фокус после подтверждённой команды — на обновлённый экран, не на body.
            await goto("#/campaigns/" + state["d4"])
            await wait_text(".page-head .tag", "Черновик")
            await page.click("#start-campaign")
            await wait_selector("dialog[open]")
            await page.click("#dialog-confirm")
            await wait_text("#notice", "Сервер подтвердил состояние")
            await asyncio.sleep(0.3)
            assert await page.evaluate("document.activeElement.tagName") == "MAIN"
        await check("S11-keyboard-themes", s11)

        # --- S14 нулевые доставки: «Отправок нет», предупреждение, сразу Completed (E10-REQ-04/20/22) ---
        async def s14():
            status, _, _ = api_call("POST", "contacts",
                                    {"channels": [{"channel": "email", "address": "zero-ui@example.test"}]})
            assert status == 201
            cid = await create_draft("Нулевая рассылка", "Текст нулевой", ["telegram"], ["zero-ui@example.test"])
            state["zero"] = cid
            await wait_selector("#no-deliveries")
            assert "Отправок нет" in await page.locator("#no-deliveries").text_content()
            await wait_text("#delivery-progress", "0%")
            rows = await page.locator(".facts div").all_text_contents()
            assert any("Создано отправок" in r and "0" in r for r in rows)
            assert any("Пропущено пар" in r and "1" in r for r in rows)
            await page.click("#start-campaign")
            await wait_selector("dialog[open]")
            assert "Отправок нет: кампания может завершиться сразу после запуска." in await page.locator("dialog").text_content()
            await page.click("#dialog-confirm")
            await wait_text("#notice", "Сервер подтвердил состояние: Завершена")
            await wait_campaign_status({"Завершена"})
        await check("S14-zero-deliveries", s14)

        # --- S15 ошибки контакта сохраняют ввод: 409 занятый адрес, 400 невалидный email (E10-REQ-13) ---
        async def s15():
            await goto("#/contacts/new")
            await wait_selector("#contact-name")
            await page.fill("#contact-name", "Занятый адрес")
            await page.fill("#contact-channel-email", "mark-ui@example.test")
            await page.click("#save-contact")
            await wait_selector("form .error, form .field-error")
            assert await current_hash() == "#/contacts/new"
            assert await page.input_value("#contact-name") == "Занятый адрес"
            assert await page.input_value("#contact-channel-email") == "mark-ui@example.test"
            assert "занят" in (await page.locator("form .error").text_content()).lower()
            await goto("#/contacts/new")
            await wait_selector("#contact-name")
            await page.fill("#contact-channel-email", "not-an-email")
            await page.click("#save-contact")
            await wait_selector("form .error, form .field-error")
            assert await current_hash() == "#/contacts/new"
            assert await page.input_value("#contact-channel-email") == "not-an-email"
        await check("S15-contact-errors", s15)

        # --- S16 убранный канал исключает пару operators из POST (E10-REQ-15) ---
        async def s16():
            await goto("#/campaigns/new")
            await wait_selector("#campaign-name")
            await page.fill("#campaign-name", "Снятый канал")
            await page.fill("#campaign-text", "Текст снятого канала")
            await page.check("#channel-email")
            await page.check("#channel-telegram")
            await page.locator("#operators-details summary").click()
            await page.select_option("#operator-email", "EmailMockAgnostic")
            await page.uncheck("#channel-email")
            await set_pager_size("#contact-picker", 20)
            await pick_contact("mark-ui@example.test")
            await page.click("#save-draft")
            await wait_text(".page-head h1", "Снятый канал")
            posts = [r for r in requests_log if r["method"] == "POST" and urlsplit(r["url"]).path == "/api/campaigns"]
            body = json.loads(posts[-1]["post_data"])
            assert body["channels"] == ["telegram"]
            assert "operators" not in body or all(p["channel"] != "email" for p in body["operators"])
        await check("S16-operator-pair-removed", s16)

        # --- S17 пустая страница отправок отличима от 404 (E10-REQ-05) ---
        async def s17():
            beyond = await page.evaluate("""async (id) => {
                const r = await fetch('/api/campaigns/' + id + '/deliveries?pageNumber=99&pageSize=1');
                return {status: r.status, body: await r.json()};
            }""", state["d2"])
            assert beyond["status"] == 200 and beyond["body"]["items"] == [] and beyond["body"]["totalCount"] >= 1
            missing = await page.evaluate("""async () => {
                const r = await fetch('/api/campaigns/00000000-0000-0000-0000-000000000000/deliveries');
                return {status: r.status, type: r.headers.get('content-type')};
            }""")
            assert missing["status"] == 404 and "problem+json" in missing["type"]
        await check("S17-empty-page", s17)

        # --- S18 строка списка и один GET /api/campaigns на страницу (E10-REQ-02) ---
        async def s18():
            await goto("#/contacts")
            await wait_selector("#contacts-list")
            mark = len(requests_log)
            await goto("#/campaigns")
            await wait_selector("#campaigns-list")
            await asyncio.sleep(0.5)
            new = requests_log[mark:]
            lists = [r for r in new if r["method"] == "GET" and urlsplit(r["url"]).path == "/api/campaigns"]
            details = [r for r in new if r["method"] == "GET" and UUID_RE.search(urlsplit(r["url"]).path)]
            assert len(lists) == 1, "один GET /api/campaigns на страницу"
            assert not details, "запрос на каждую строку списка"
            row = page.locator("#campaigns-list li").first
            assert (await row.locator(".row-name").text_content()).strip()
            tag = (await row.locator(".tag").text_content()).strip()
            assert tag in {"Формируется", "Черновик", "Идёт отправка", "На паузе", "Завершена", "Ошибка"}
            date = (await row.locator(".row-date").text_content()).strip()
            assert date and date != "—" and re.search(r"\d", date)
        await check("S18-list-row", s18)

        # --- S19 стаб: Forming, null пропусков, пустые channels (E10-REQ-03) ---
        async def s19():
            sid = str(uuid.uuid4())
            async def forming(route):
                await route.fulfill(status=200, content_type="application/json", body=json.dumps({
                    "campaign": {"id": sid, "name": "Историческая", "messageText": "Текст истории",
                                 "status": "Forming", "createdAt": "2026-12-24T10:00:00Z",
                                 "updatedAt": None, "startedAt": None, "completedAt": None},
                    "deliveries": {"total": 0, "waiting": 0, "inProgress": 0, "sent": 0, "failed": 0},
                    "formation": {"selectedContactCount": 2, "channels": [],
                                  "createdDeliveryCount": 0, "skippedDeliveryCount": None}}))
            await page.route("**/api/campaigns/" + sid, forming)
            try:
                await goto("#/campaigns/" + sid)
                await wait_text(".facts", "Ещё неизвестно")
                facts = await page.locator(".facts").first.text_content()
                assert "Нет данных" in facts
                await wait_text(".page-head .tag", "Формируется")
            finally:
                await page.unroute("**/api/campaigns/" + sid)
        await check("S19-stub-forming", s19)

        # --- S20 ручное обновление сводки (#154) ---
        async def s20():
            cid = str(uuid.uuid4())
            requests = 0

            async def summary(route):
                nonlocal requests
                requests += 1
                await route.fulfill(status=200, json={
                    "campaign": {"id": cid, "name": "Сводка", "messageText": "Текст", "status": "InProgress"},
                    "formation": {"selectedContactCount": 2, "channels": ["email", "telegram"],
                                  "createdDeliveryCount": 4, "skippedDeliveryCount": 0, "plannedReachCount": 2},
                    "deliveries": {"total": 4, "waiting": 1, "inProgress": 0, "sent": 2,
                                   "failed": 0, "unknown": 1, "cancelled": 0},
                    "summary": {"deliveryProgressPercent": 75, "confirmedReachCount": 1, "reachPercent": 50,
                                "routeNotices": [{"channel": "telegram", "operator": "telegram-bot", "reason": "Quota"}]
                                + ([{"channel": "email", "operator": "EmailMockAgnostic", "reason": "Idle"}]
                                   if requests > 1 else [])},
                })

            pattern = "**/api/campaigns/" + cid
            await page.route(pattern, summary)
            try:
                await goto("#/campaigns/" + cid)
                await wait_text("#delivery-progress", "75%")
                await wait_text("#confirmed-reach", "1 из 2 (50%)")
                await wait_text('#route-notices [data-reason="Quota"]', "Ожидание квоты")
                assert not await page.locator('#route-notices [data-reason="Idle"]').count()
                assert await page.locator('a[href^="#/deliveries/"], #deliveries-details').count() == 0
                await page.click("#refresh-card")
                await wait_text('#route-notices [data-reason="Idle"]', "Email")
                await wait_text(".page-head .tag", "Идёт отправка")
                assert requests == 2
            finally:
                await page.unroute(pattern)
        await check("S20-summary-refresh", s20)

        # --- S21 стаб: незнакомый канал sms сохраняется формой и PATCH (E10-REQ-12) ---
        async def s21():
            cid = str(uuid.uuid4())
            contact = {"id": cid, "displayName": "Незнакомый", "createdAt": "2026-12-24T10:00:00Z",
                       "updatedAt": "2026-12-24T10:00:00Z",
                       "channels": [{"channel": "email", "address": "unknown-ui@example.test"},
                                    {"channel": "sms", "address": "+70001234567"}]}
            async def contact_route(route):
                if route.request.method == "PATCH":
                    body = json.loads(route.request.post_data)
                    echo = dict(contact, channels=body["channels"])
                    await route.fulfill(status=200, content_type="application/json", body=json.dumps(echo))
                else:
                    await route.fulfill(status=200, content_type="application/json", body=json.dumps(contact))
            await page.route("**/api/contacts/" + cid, contact_route)
            try:
                await goto("#/contacts/" + cid)
                await wait_selector("#contact-channel-sms")
                assert await page.input_value("#contact-channel-sms") == "+70001234567"
                await page.click("#save-contact")
                await wait_text("#notice", "Адреса заменены")
                patches = [r for r in requests_log if r["method"] == "PATCH" and urlsplit(r["url"]).path == "/api/contacts/" + cid]
                assert patches, "PATCH не отправлен"
                channels = json.loads(patches[-1]["post_data"])["channels"]
                assert {"channel": "sms", "address": "+70001234567"} in channels
                assert {"channel": "email", "address": "unknown-ui@example.test"} in channels
                assert await page.input_value("#contact-channel-sms") == "+70001234567"
            finally:
                await page.unroute("**/api/contacts/" + cid)
        await check("S21-stub-unknown-channel", s21)

        # --- S22 запоздалый ответ сводки прежней кампании ---
        async def s22():
            fc = state["failed_campaign"]
            requested = asyncio.Event()
            allow_response = asyncio.Event()

            async def delayed(route):
                requested.set()
                await allow_response.wait()
                await route.continue_()

            pattern = "**/api/campaigns/" + fc
            await page.route(pattern, delayed)
            try:
                await goto("#/campaigns/" + fc)
                await asyncio.wait_for(requested.wait(), timeout=10)
                await goto("#/campaigns/" + state["d2"])
                await wait_text(".page-head h1", "Конфликтный черновик")
                async with page.expect_response(lambda response: response.url.endswith("/api/campaigns/" + fc)):
                    allow_response.set()
                assert "Конфликтный черновик" in await page.locator(".page-head h1").text_content()
            finally:
                allow_response.set()
                await page.unroute(pattern)
        await check("S22-stale-summary", s22)

        # --- S23 обрыв каталога операторов: ошибка с повтором, ввод сохраняется (M5, E10-REQ-07) ---
        async def s23():
            await goto("#/campaigns/new")
            await wait_selector("#campaign-name")
            await page.check("#channel-email")
            await page.locator("#operators-details summary").click()
            await page.wait_for_function("document.querySelectorAll('#operator-email option').length >= 2")
            # Обрыв чтения: блок ошибки с повтором; прежний список не подменяется пустым.
            await page.route(re.compile(r"/api/operators$"), lambda route: route.abort())
            await goto("#/campaigns")
            await goto("#/campaigns/new")
            await wait_selector("#campaign-name")
            await page.fill("#campaign-name", "Обрыв каталога")
            await page.fill("#campaign-text", "Текст обрыва каталога")
            await page.check("#channel-email")
            await page.locator("#operators-details summary").click()
            await wait_selector("#operators-details .error-block")
            assert "Каталог операторов недоступен" in await page.locator("#operators-details .error-block").text_content()
            options = await page.locator("#operator-email option").evaluate_all("els => els.map(e => e.value)")
            assert "EmailMockAgnostic" in options, "каталог подменён пустым списком"
            assert await page.input_value("#campaign-name") == "Обрыв каталога"
            assert await page.input_value("#campaign-text") == "Текст обрыва каталога"
            await page.unroute(re.compile(r"/api/operators$"))
            await page.locator("#operators-details .error-block button", has_text="Повторить чтение").click()
            await page.wait_for_function("document.querySelectorAll('#operator-email option').length >= 2")
            assert await page.locator("#operators-details .error-block").count() == 0
            assert await page.input_value("#campaign-name") == "Обрыв каталога"
            assert await page.input_value("#campaign-text") == "Текст обрыва каталога"
        await check("S23-operator-catalog", s23)

        # --- S24 повторная отметка канала сбрасывает оператора на «Авто» (правки ревью 116) ---
        async def s24():
            # Промежуточный маршрут гарантирует свежую форму: тот же hash не перезапускает onRoute.
            await goto("#/campaigns")
            await goto("#/campaigns/new")
            await wait_selector("#campaign-name")
            await page.fill("#campaign-name", "Повторная отметка")
            await page.fill("#campaign-text", "Текст повторной отметки")
            await page.check("#channel-email")
            if await page.locator("#operators-details").get_attribute("open") is None:
                await page.locator("#operators-details summary").click()
            await page.select_option("#operator-email", "EmailMockAgnostic")
            await page.uncheck("#channel-email")
            await page.check("#channel-email")
            assert await page.input_value("#operator-email") == "", "повторная отметка воскресила прежний выбор"
            await set_pager_size("#contact-picker", 20)
            await pick_contact("mark-ui@example.test")
            await page.click("#save-draft")
            # Без явного оператора два включённых Email дают 400 с подсказкой; главное —
            # тело POST не содержит воскрешённую пару email (с ней черновик создался бы молча).
            await wait_selector("#operators-details .field-error")
            posts = [r for r in requests_log if r["method"] == "POST" and urlsplit(r["url"]).path == "/api/campaigns"]
            body = json.loads(posts[-1]["post_data"])
            assert body["channels"] == ["email"]
            assert "operators" not in body or all(p["channel"] != "email" for p in body["operators"])
        await check("S24-operator-recheck-auto", s24)

        # --- S25 импорт JSON: файл 10 001 записи, номера пропусков, повтор без дублей (#144) ---
        async def s25():
            records = []
            for n in range(1, 10002):
                if n == 1:
                    records.append({"channels": [{"channel": "email", "address": "bad"}]})
                elif n == 9999:
                    records.append({"channels": [{"channel": "email", "address": "import2@example.test"}]})
                elif n == 10001:
                    records.append({"channels": [{"channel": "telegram", "address": "0"}]})
                else:
                    records.append({"displayName": "Импорт " + str(n),
                                    "channels": [{"channel": "email", "address": "import" + str(n) + "@example.test"}]})
            path = RUN / "import-10001.json"
            path.write_text(json.dumps(records, ensure_ascii=False), encoding="utf-8")
            before = api_call("GET", "contacts?pageSize=1")[2]["totalCount"]
            await goto("#/contacts/import")
            await wait_selector("#import-file")
            await page.set_input_files("#import-file", str(path))
            await wait_text("#import-summary", "Записей: 10001")
            await wait_text("#import-summary", "Пакетов: 2")
            await page.click("#run-import")
            await wait_text("#import-result", "Импорт завершён", timeout=240)
            text = await page.locator("#import-result").text_content()
            assert "Сохранено контактов: 9998" in text and "Пропущено записей: 3" in text
            numbers = await page.locator("#import-skipped tbody tr td:first-child").all_text_contents()
            assert numbers == ["1", "9999", "10001"], "номера пропусков: " + str(numbers)
            reasons = await page.locator("#import-skipped tbody tr td:last-child").all_text_contents()
            assert all(r.strip() for r in reasons)
            assert api_call("GET", "contacts?pageSize=1")[2]["totalCount"] == before + 9998
            packets = [json.loads(r["post_data"])["firstRecordNumber"] for r in requests_log
                       if r["method"] == "POST" and urlsplit(r["url"]).path == "/api/contacts/import"]
            assert packets == [1, 10001], "панель отправила пакеты не последовательно: " + str(packets)
            # Повторная загрузка того же файла после потери ответа не создаёт дублей.
            await page.set_input_files("#import-file", str(path))
            await wait_text("#import-summary", "Записей: 10001")
            await page.click("#run-import")
            await wait_text("#import-result", "Импорт завершён", timeout=240)
            text = await page.locator("#import-result").text_content()
            assert "Сохранено контактов: 0" in text and "Пропущено записей: 10001" in text
            assert api_call("GET", "contacts?pageSize=1")[2]["totalCount"] == before + 9998
        await check("S25-import-json", s25)

        # --- S26 импорт CSV: кавычки и запятые, ошибки и дубли с номерами записей (#144) ---
        async def s26():
            csv_rows = [
                "displayName,email,telegram",
                "\"Ким,\nАнна\",csv-anna@example.test,",
                "Без адреса,,",
                "Дубль,csv-anna@example.test,",
                "Ошибка,not-an-email,",
                "\"Чат \"\"42\"\"\",,42",
            ]
            csv_rows += [f",csv-{n}@example.test," for n in range(1, 9996)]
            csv_rows.append('""')
            csv_text = "\n".join(csv_rows)
            path = RUN / "import.csv"
            path.write_text(csv_text, encoding="utf-8")
            before = api_call("GET", "contacts?pageSize=1")[2]["totalCount"]
            await goto("#/contacts/import")
            await wait_selector("#import-file")
            await page.set_input_files("#import-file", str(path))
            await wait_text("#import-summary", "Записей: 10001")
            await wait_text("#import-summary", "Пакетов: 2")
            request_start = len(requests_log)
            await page.click("#run-import")
            await wait_text("#import-result", "Импорт завершён", timeout=240)
            text = await page.locator("#import-result").text_content()
            assert "Сохранено контактов: 9997" in text and "Пропущено записей: 4" in text
            numbers = await page.locator("#import-skipped tbody tr td:first-child").all_text_contents()
            assert numbers == ["2", "3", "4", "10001"], "номера пропусков CSV: " + str(numbers)
            body = await page.locator("#import-skipped").text_content()
            assert "Дубль" in body and "Ошибка" in body and "Без адреса" in body
            values = await page.locator("#import-skipped tbody tr td:nth-child(2)").all_text_contents()
            assert values[-1].strip() == "—", "исходное значение записи 10001: " + str(values[-1])
            reasons = await page.locator("#import-skipped tbody tr td:last-child").all_text_contents()
            assert "Укажите хотя бы один адрес контакта." in reasons[-1]
            assert api_call("GET", "contacts?pageSize=1")[2]["totalCount"] == before + 9997
            new_posts = [r for r in requests_log[request_start:]
                         if r["method"] == "POST" and urlsplit(r["url"]).path == "/api/contacts/import"]
            assert [json.loads(r["post_data"])["firstRecordNumber"] for r in new_posts] == [1, 10001]
            sent = [contact for post in new_posts for contact in json.loads(post["post_data"])["contacts"]]
            assert sent[0]["displayName"] == "Ким," + os.linesep + "Анна", repr(sent[0])
            assert sent[1]["channels"] == []
            assert sent[4]["displayName"] == 'Чат "42"'
            assert sent[4]["channels"] == [{"channel": "telegram", "address": "42"}]
            assert sent[-1]["channels"] == []

            unclosed = RUN / "import-unclosed.csv"
            unclosed.write_text('email\n"unfinished\nanother@example.test', encoding="utf-8")
            await page.set_input_files("#import-file", str(unclosed))
            await wait_text("#import-parse-error", "не закрыта кавычка")
            after_error = [r for r in requests_log[request_start:]
                           if r["method"] == "POST" and urlsplit(r["url"]).path == "/api/contacts/import"]
            assert len(after_error) == len(new_posts), "ошибка разбора отправила пакет"
        await check("S26-import-csv", s26)

        # --- S27 потеря ответа пакета: подтверждённые данные сохранены, продолжение без дублей (#144) ---
        async def s27():
            records = [{"channels": [{"channel": "email", "address": "s27-" + str(n) + "@example.test"}]}
                       for n in range(1, 10002)]
            path = RUN / "import-s27.json"
            path.write_text(json.dumps(records), encoding="utf-8")
            before = api_call("GET", "contacts?pageSize=1")[2]["totalCount"]
            await goto("#/contacts/import")
            await wait_selector("#import-file")
            await page.set_input_files("#import-file", str(path))
            await wait_text("#import-summary", "Пакетов: 2")

            async def lose_second(route):
                body = route.request.post_data or ""
                if '"firstRecordNumber":10001' in body:
                    await route.fetch()   # сервер получил и сохранил пакет
                    await route.abort()   # браузер ответа не получил
                else:
                    await route.continue_()
            await page.route(re.compile(r"/api/contacts/import$"), lose_second)
            await page.click("#run-import")
            await wait_text("#import-result", "Импорт не завершён", timeout=240)
            text = await page.locator("#import-result").text_content()
            assert "Сохранено контактов: 10000" in text
            assert "потеряна" in await page.locator("#import-error").text_content()
            assert api_call("GET", "contacts?pageSize=1")[2]["totalCount"] == before + 10001
            await page.unroute(re.compile(r"/api/contacts/import$"))
            await page.click("#run-import")
            await wait_text("#import-result", "Импорт завершён", timeout=240)
            text = await page.locator("#import-result").text_content()
            assert "Сохранено контактов: 10000" in text and "Пропущено записей: 1" in text
            assert api_call("GET", "contacts?pageSize=1")[2]["totalCount"] == before + 10001
        await check("S27-import-interrupt", s27)

        # --- S31 пустой элемент канала в импорте: пропуск без TypeError, остальные записи видны (#178) ---
        async def s31():
            records = [
                {"channels": [None]},
                {"channels": [{"channel": "email", "address": "null-channel-ok@example.test"}]},
                {"channels": [{"channel": "email", "address": "bad"}]},
            ]
            path = RUN / "import-null-channel.json"
            path.write_text(json.dumps(records), encoding="utf-8")
            before = api_call("GET", "contacts?pageSize=1")[2]["totalCount"]
            await goto("#/contacts/import")
            await wait_selector("#import-file")
            await page.set_input_files("#import-file", str(path))
            await wait_text("#import-summary", "Записей: 3")
            await page.click("#run-import")
            await wait_text("#import-result", "Импорт завершён")
            text = await page.locator("#import-result").text_content()
            assert "Сохранено контактов: 1" in text and "Пропущено записей: 2" in text
            numbers = await page.locator("#import-skipped tbody tr td:first-child").all_text_contents()
            assert numbers == ["1", "3"], "номера пропусков с пустым каналом: " + str(numbers)
            values = await page.locator("#import-skipped tbody tr td:nth-child(2)").all_text_contents()
            assert values[0].strip() == "—" and "bad" in values[1], "исходные значения пропусков: " + str(values)
            reasons = await page.locator("#import-skipped tbody tr td:last-child").all_text_contents()
            assert "Укажите канал и адрес для каждой записи." in reasons[0], "причина пропуска: " + str(reasons[0])
            assert reasons[1].strip(), "нет причины второго пропуска"
            assert api_call("GET", "contacts?pageSize=1")[2]["totalCount"] == before + 1
        await check("S31-import-null-channel", s31)

        # --- S28 поиск и фильтр канала в справочнике и форме кампании (#145) ---
        async def s28():
            status, _, contact = api_call("POST", "contacts", {
                "displayName": "Поиск Два",
                "channels": [{"channel": "email", "address": "search-two@example.test"},
                             {"channel": "telegram", "address": "777001"}]})
            assert status == 201
            cid = contact["id"]
            async def select_subscription(selector, value):
                async with page.expect_response(lambda response: "/api/contacts?" in response.url
                        and "subscribed=" + value in response.url):
                    await page.select_option(selector, value)

            # Справочник: поиск по каждому адресу возвращает один и тот же контакт.
            await goto("#/contacts")
            await wait_selector("#contacts-search")
            await page.fill("#contacts-search", "777001")
            await page.locator("#contacts-search").press("Enter")
            await select_subscription("#contacts-subscription", "false")
            await wait_text("#contacts-list", "Поиск Два")
            await select_subscription("#contacts-subscription", "true")
            await wait_text("#app", "Ничего не найдено")
            dc("exec", "-T", "packcall.db", "psql", "-U", "packcall", "-d", "packcall",
                "-v", "ON_ERROR_STOP=1", "-c",
                "INSERT INTO telegram_registration_sessions "
                "(id,bot_id,chat_id,code_attempts,contact_id,confirmed_at,created_at,updated_at) "
                "VALUES (gen_random_uuid(),777,777001,0,'" + cid + "',clock_timestamp(),clock_timestamp(),clock_timestamp())")
            await select_subscription("#contacts-subscription", "true")
            await wait_text("#contacts-list", "Поиск Два")
            await page.select_option("#contacts-subscription", "")
            await page.fill("#contacts-search", "search-two@example.test")
            await page.locator("#contacts-search").press("Enter")
            await wait_text("#contacts-list", "Поиск Два")
            assert await page.locator("#contacts-list a").first.get_attribute("href") == "#/contacts/" + cid
            await page.fill("#contacts-search", "777001")
            await page.locator("#contacts-search").press("Enter")
            await wait_text("#contacts-list", "Поиск Два")
            assert await page.locator("#contacts-list a").first.get_attribute("href") == "#/contacts/" + cid
            assert await page.locator("#contacts-list li").count() == 1
            # Фильтр канала вместе с поиском: контакт с двумя каналами виден в обоих каналах.
            await page.select_option("#contacts-channel", "telegram")
            await wait_text("#contacts-list", "Поиск Два")
            await page.fill("#contacts-search", "search-two@example.test")
            await page.locator("#contacts-search").press("Enter")
            await page.select_option("#contacts-channel", "email")
            await wait_text("#contacts-list", "Поиск Два")
            assert await page.locator("#contacts-list li").count() == 1
            await page.fill("#contacts-search", "")
            await page.locator("#contacts-search").press("Enter")
            await page.select_option("#contacts-channel", "")
            # Форма кампании: поиск по обоим адресам, ручной выбор сохраняется при смене запроса.
            await goto("#/campaigns/new")
            await wait_selector("#picker-search")
            await page.fill("#picker-search", "search-two@example.test")
            await page.locator("#picker-search").press("Enter")
            await wait_text("#contact-picker", "Поиск Два")
            await page.locator("#contact-picker .pick input").first.check()
            await wait_text("#picked-count", "Выбрано контактов: 1")
            await page.fill("#picker-search", "777001")
            await page.locator("#picker-search").press("Enter")
            await wait_text("#contact-picker", "Поиск Два")
            assert await page.locator("#contact-picker .pick input").first.is_checked()
            await select_subscription("#picker-subscription", "true")
            await wait_text("#contact-picker", "Поиск Два")
            dc("exec", "-T", "packcall.db", "psql", "-U", "packcall", "-d", "packcall",
                "-v", "ON_ERROR_STOP=1", "-c",
                "UPDATE telegram_registration_sessions SET unsubscribed_at=clock_timestamp() WHERE chat_id=777001")
            await select_subscription("#picker-subscription", "false")
            await wait_text("#contact-picker", "Поиск Два")
            assert await page.locator("#contact-picker .pick input").first.is_checked()
            await page.select_option("#picker-subscription", "")
            await page.select_option("#picker-channel", "telegram")
            await wait_text("#contact-picker", "Поиск Два")
            await page.select_option("#picker-channel", "")
            await page.fill("#picker-search", "нет такого контакта")
            await page.locator("#picker-search").press("Enter")
            await wait_text("#contact-picker", "Ничего не найдено")
            assert (await page.locator("#picked-count").text_content()).strip() == "Выбрано контактов: 1"
            await page.fill("#picker-search", "search-two@example.test")
            await page.locator("#picker-search").press("Enter")
            await wait_text("#contact-picker", "Поиск Два")
            assert await page.locator("#contact-picker .pick input").first.is_checked()
            # Ручной черновик: снимок адреса сохраняется после смены адреса контакта.
            await page.fill("#campaign-name", "Поиск ручной")
            await page.fill("#campaign-text", "Текст поиска")
            await page.check("#channel-email")
            await page.locator("#operators-details summary").click()
            await page.select_option("#operator-email", "EmailMockAgnostic")
            await page.click("#save-draft")
            await wait_text(".page-head h1", "Поиск ручной")
            manual_id = UUID_RE.search(await current_hash()).group(0)
            formation = api_call("GET", "campaigns/" + manual_id)[2]["formation"]
            assert formation["selectedContactCount"] == 1 and formation["createdDeliveryCount"] == 1
            delivery = api_call("GET", "campaigns/" + manual_id + "/deliveries?pageSize=10")[2]["items"][0]
            assert delivery["recipientId"] == cid and delivery["recipientEmail"] == "search-two@example.test"
            assert api_call("PATCH", "contacts/" + cid, {
                "channels": [{"channel": "email", "address": "changed@example.test"},
                             {"channel": "telegram", "address": "777001"}]})[0] == 200
            after = api_call("GET", "campaigns/" + manual_id + "/deliveries?pageSize=10")[2]["items"][0]
            assert after["recipientEmail"] == "search-two@example.test"
            # Выбор всего справочника: снимок включает все контакты, поиск не ограничивает режим all.
            await goto("#/campaigns/new")
            await wait_selector("#selection-all")
            await page.check("#selection-all")
            await page.fill("#campaign-name", "Поиск весь справочник")
            await page.fill("#campaign-text", "Текст поиска")
            await page.check("#channel-email")
            await page.locator("#operators-details summary").click()
            await page.select_option("#operator-email", "EmailMockAgnostic")
            total = api_call("GET", "contacts?pageSize=1")[2]["totalCount"]
            await page.click("#save-draft")
            await wait_text(".page-head h1", "Поиск весь справочник", timeout=120)
            all_id = UUID_RE.search(await current_hash()).group(0)
            formation = api_call("GET", "campaigns/" + all_id)[2]["formation"]
            assert formation["selectedContactCount"] == total
        await check("S28-search", s28)

        # --- S29 отмена формирования: длительность, кнопка, гонка с Draft (#146) ---
        async def s29():
            sid = str(uuid.uuid4())
            created = (datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(seconds=90)).strftime("%Y-%m-%dT%H:%M:%SZ")
            card_state = {"status": "Forming"}
            def card():
                return {"campaign": {"id": sid, "name": "Отмена формирования", "messageText": "Текст",
                                     "status": card_state["status"], "createdAt": created, "updatedAt": None,
                                     "startedAt": None, "completedAt": None},
                        "deliveries": {"total": 0, "waiting": 0, "inProgress": 0, "sent": 0, "failed": 0},
                        "formation": {"selectedContactCount": 1, "channels": ["email"],
                                      "createdDeliveryCount": 0, "skippedDeliveryCount": None}}
            async def card_route(route):
                await route.fulfill(status=200, content_type="application/json", body=json.dumps(card()))
            await page.route("**/api/campaigns/" + sid, card_route)
            try:
                await goto("#/campaigns/" + sid)
                await wait_text(".page-head .tag", "Формируется")
                await wait_selector("#cancel-forming")
                assert "мин" in await page.locator("#forming-duration").text_content()
                # Отмена выигрывает: 204 и возврат к списку.
                async def cancel_ok(route):
                    await route.fulfill(status=204, body="")
                await page.route("**/api/campaigns/" + sid + "/cancel", cancel_ok)
                await page.click("#cancel-forming")
                await wait_selector("#dialog-confirm")
                await page.click("#dialog-confirm")
                await wait_text("#notice", "Формирование отменено")
                assert await current_hash() == "#/campaigns"
                await page.unroute("**/api/campaigns/" + sid + "/cancel")
                # Отмена проигрывает: 409, карточка перечитана и показывает фактический Draft.
                card_state["status"] = "Forming"
                async def cancel_conflict(route):
                    card_state["status"] = "Draft"
                    await route.fulfill(status=409, content_type="application/problem+json",
                                        body=json.dumps({"status": 409, "title": "Операция недоступна в текущем состоянии"}))
                await page.route("**/api/campaigns/" + sid + "/cancel", cancel_conflict)
                await goto("#/campaigns/" + sid)
                await wait_text(".page-head .tag", "Формируется")
                await page.click("#cancel-forming")
                await wait_selector("#dialog-confirm")
                await page.click("#dialog-confirm")
                await wait_text(".page-head .tag", "Черновик")
                assert "больше не формируется" in await page.locator("#notice").text_content()
                assert await page.locator("#cancel-forming").count() == 0
            finally:
                await page.unroute("**/api/campaigns/" + sid)
                await page.unroute("**/api/campaigns/" + sid + "/cancel")
        await check("S29-cancel-forming", s29)

        # --- S30 окружение и одно окно подтверждения: охват 2 из 3 (#147) ---
        async def s30():
            mark = len(requests_log)
            await goto("#/campaigns")
            await wait_text("#environment-badge", "Окружение: test")
            for channels in (
                [{"channel": "email", "address": "reach-two@example.test"}, {"channel": "telegram", "address": "900301"}],
                [{"channel": "email", "address": "reach-one@example.test"}],
                [{"channel": "telegram", "address": "900302"}],
            ):
                status, _, _ = api_call("POST", "contacts", {"channels": channels})
                assert status == 201
            await goto("#/campaigns/new")
            await wait_selector("#campaign-name")
            await page.fill("#campaign-name", "Охват 2 из 3")
            await page.fill("#campaign-text", "Текст охвата")
            await page.check("#channel-email")
            await page.locator("#operators-details summary").click()
            await page.select_option("#operator-email", "EmailMockAgnostic")
            for addr in ("reach-two@example.test", "reach-one@example.test", "900302"):
                await page.fill("#picker-search", addr)
                await page.locator("#picker-search").press("Enter")
                await wait_text("#contact-picker", addr)
                await page.locator("#contact-picker .pick input").first.check()
            await wait_text("#picked-count", "Выбрано контактов: 3")
            # Enter в поиске не отправляет форму черновика.
            assert await current_hash() == "#/campaigns/new"
            assert not any(r["method"] == "POST" and urlsplit(r["url"]).path == "/api/campaigns"
                           for r in requests_log[mark:])
            await page.click("#save-draft")
            await wait_text(".page-head h1", "Охват 2 из 3")
            cid = UUID_RE.search(await current_hash()).group(0)
            await page.click("#start-campaign")
            await wait_selector("dialog[open]")
            lines = " ".join(await page.locator(".dialog-line").all_text_contents())
            assert "Охват 2 из 3" in lines and "Окружение: test" in lines and "Текст охвата" in lines
            assert "Контактов: 3" in lines and "Планируемый охват: 2" in lines
            assert (await page.locator("#dialog-confirm").text_content()).strip() == "Отправить"
            # Отмена сохраняет черновик без запуска.
            await page.locator("dialog button", has_text="Отмена").click()
            await asyncio.sleep(0.3)
            assert not any(r["method"] == "POST" and urlsplit(r["url"]).path == "/api/campaigns/" + cid + "/start"
                           for r in requests_log[mark:])
            assert (await page.locator(".page-head .tag").text_content()).strip() == "Черновик"
            # Одно подтверждение запускает одну кампанию.
            await page.click("#start-campaign")
            await wait_selector("dialog[open]")
            await page.click("#dialog-confirm")
            await wait_text("#notice", "Сервер подтвердил состояние")
            await wait_campaign_status({"Завершена"})
            starts = [r for r in requests_log
                      if r["method"] == "POST" and urlsplit(r["url"]).path == "/api/campaigns/" + cid + "/start"]
            assert len(starts) == 1
        await check("S30-confirmation-reach", s30)

        # --- S32 выбор категорий и отдельный запуск повтора (#155) ---
        async def s32():
            parent = state["failed_campaign"]
            await goto("#/campaigns/" + parent)
            await page.locator("#campaign-retry summary").click()
            assert await page.is_checked("#retry-failed")
            assert not await page.is_checked("#retry-unknown")
            await page.check("#retry-unknown")
            await wait_text("#retry-unknown-warning", "может получить сообщение повторно")
            await page.uncheck("#retry-failed")
            assert await page.is_enabled("#create-retry")
            await page.check("#retry-failed")
            await page.uncheck("#retry-unknown")
            before = len(requests_log)
            await page.click("#create-retry")
            await wait_text(".page-head .tag", "Черновик")
            new_id = (await current_hash()).rsplit("/", 1)[-1]
            assert new_id != parent
            writes = [r for r in requests_log[before:] if r["method"] == "POST"]
            assert len(writes) == 1 and urlsplit(writes[0]["url"]).path == "/api/campaigns/" + parent + "/retry"
            assert json.loads(writes[0]["post_data"])["categories"] == ["Failed"]
            await page.click("#start-campaign")
            await wait_selector("dialog[open]")
            await page.click("#dialog-confirm")
            await wait_text("#notice", "Сервер подтвердил состояние")
            assert any(r["method"] == "POST" and urlsplit(r["url"]).path ==
                       "/api/campaigns/" + new_id + "/start" for r in requests_log[before:])
        await check("S32-linked-retry", s32)

        # Браузер закрываем до проверки остановки: открытые keep-alive соединения
        # удерживают проброс порта Docker Desktop, а повторный старт меняет эфемерный порт.
        await context.close()
        await browser.close()

        # --- S12 остановка панели закрывает только порт UI (E10-REQ-27) ---
        # Проект прогона использует порты 0: после повторного up проверяется новый эфемерный
        # порт и живость API; постоянство стабильных 8080/8081 проверяют S00 и демо-стенд.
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

        # --- S13 OKR-1: 13 пар, отсутствие recipients/БД/реальных отправок ---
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
            assert ("GET", "/api/operators") in pairs, "панель не читала каталог операторов"
            assert ("POST", "/api/contacts/import") in pairs, "панель не импортировала контакты"
            assert ("POST", "/api/campaigns/{id}/cancel") in pairs, "панель не отменяла формирование"
            assert ("POST", "/api/campaigns/{id}/retry") in pairs, "панель не создавала черновик повтора"
            assert ("GET", "/api/environment") in pairs, "панель не читала окружение"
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
            if context is not None:
                await context.close()
            if browser is not None:
                await browser.close()
        except Exception:
            pass
        if pw is not None:
            try:
                await pw.stop()
            except Exception:
                pass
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
