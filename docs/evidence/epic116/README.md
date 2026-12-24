# Evidence эпика 116 — веб-панель управления рассылками

Тематический evidence-каталог (не привязан к тегу): результаты приёмки веб-панели
`ui/` и применимых локальных проверок README на коммите реализации.
Правила доказательств — [`docs/EVIDENCE.md`](../../EVIDENCE.md).

- **Commit SHA прогона:** `7c6a426af42dc96012ac518ef59565012a3782b1` (полный, `git rev-parse HEAD`).
- **Рабочее дерево на прогоне:** чистое (`git status --porcelain` пуст).
- **Дата прогона:** 2026-12-24.
- **Идентификатор UI-прогона:** `tests/acceptance/ui/run-20261224-203233` (вне Git).
- **Идентификатор PostgreSQL-прогона:** `artifacts/performance/e14fb0f8-ad8e-4700-a47e-24b7dfc44c91` (вне Git).
- Подробный журнал: [`execution-record.md`](execution-record.md).

## Версии окружения

| Компонент | Версия |
|---|---|
| ОС | Windows 11 Pro |
| .NET SDK | 11.0.100 (target проектов `net10.0`) |
| Docker Engine / Compose | 29.8.2 / v5.6.0 (Linux containers) |
| Python | 3.14.5 (базовый и venv приёмки) |
| playwright / pytest / jsonschema | 1.66.1 / 9.2.0 / 4.26.0 |
| Браузер приёмки | системный Chrome 159.0.8154.113, headless (`channel="chrome"`) |
| Вендор панели | Vue 3.5.48, Pico CSS 2.1.1, Caddy 2.10.2-alpine |

SHA256 вендорных файлов:

- `ui/vendor/vue.global.prod.js`: `9cbaaaee9dbf12051365b6564302bf263ba9bb1779a00ec4947e70e4521fde8e`
- `ui/vendor/pico.min.css`: `fbc9a63fc9fc9f72d12fd7fc9806e11fa9f77ae4f9cad146b27003a1119ba3db`

## Итог

- Сквозная приёмка UI: **24 из 24 проверок зелёные**, статус `passed` (15 базовых сценариев,
  8 проверок Matrix Test Audit и регрессия S22 запоздалых отправок; патчи ревью добавили
  утверждение причины 409, фокус после подтверждённой команды и расширенную клавиатурную досягаемость).
- **OKR-1: 15/15** пар метода и пути из API.md сопоставлены запросам панели;
  запросов к `/api/recipients` — 0, внешних запросов браузера — 0, прямых обращений
  к БД и реальных отправок нет (стенд `test`, эмуляторы Email и Telegram).
- Исторические состояния, не создаваемые действующим API (`Forming`/null пропусков,
  пустые `channels`, пустой адрес доставки, незнакомый канал), покрыты стабом HTTP
  (`page.route` + `route.fulfill`, wire-формат PascalCase и поля OpenAPI) — S19–S21.
- Локальные проверки README на том же коммите: сборка Release — 0 ошибок;
  UTF-8 — 209 файлов; CI unittest — 21 тест; PostgreSQL-набор — **809 тестов, 0 пропусков**;
  offline pytest — 79 тестов (158 с подтестами), 0 пропусков; четыре Docker-образа собраны.
- Пропуски и ограничения перечислены в [`execution-record.md`](execution-record.md#пропуски-и-ограничения).

## Воспроизведение

```powershell
# из корня репозитория на коммите 7c6a426af42dc96012ac518ef59565012a3782b1
py -3.14 -m venv $HOME/.venvs/packcall-ui
& "$HOME/.venvs/packcall-ui/Scripts/python.exe" -m pip install -r tests/acceptance/ui/requirements.txt
& "$HOME/.venvs/packcall-ui/Scripts/python.exe" tests/acceptance/ui/run.py
dotnet build PackCall.slnx -c Release
python scripts/ci/check_utf8_sources.py
python -m unittest discover -s tests/tools/ci -p "test_*.py" -v
python scripts/performance/postgres_tests.py
python -m pip install -r scripts/performance/requirements.txt
python -m pytest tests/tools/performance -q --junitxml=artifacts/python-offline.xml
python scripts/ci/check_junit.py --forbid-skipped artifacts/python-offline.xml
docker build -f src/PackCall.Api/Dockerfile -t packcall-api .
docker build -f src/PackCall.Worker/Dockerfile -t packcall-worker .
docker build -f src/PackCall.Migrator/Dockerfile -t packcall-migrator .
docker build -f tests/Emulators/Email/Dockerfile -t packcall-test-email-operator tests/Emulators/Email
```

Инструкции включения/отключения панели — [`ui/README.md`](../../../ui/README.md),
приёмка — [`tests/acceptance/ui/README.md`](../../../tests/acceptance/ui/README.md).
