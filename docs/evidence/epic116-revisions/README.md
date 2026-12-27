# Evidence правок панели 116 — листбокс операторов, два compose-файла, стабильные порты

Тематический evidence-каталог (не привязан к тегу): результаты реализации и приёмки
плана `_bmad-output/initiative-packcall/plan-116-ui-revisions.md` (правки владельца
после демо-стенда эпика 116). Правила доказательств — [`docs/EVIDENCE.md`](../../EVIDENCE.md).
Исторический evidence эпика 116 — [`docs/evidence/epic116/`](../epic116/README.md), не переписывался.

- **Commit SHA основных прогонов:** `86b74c5531d88b0ddd4226189851b9317f4f74fc` (полный, `git rev-parse HEAD`; ветка `116-ui-revisions`).
- **Commit SHA финальных гейтов и prod_compose:** `602c15c7305c975fe16cd02f8b6ece7b22bb12be` и `133761f1bcd990f619959794285a3fd4d96435cc` (отличия от основного SHA — только исправления harness `prod_compose.py`, продуктовый код идентичен).
- **Commit SHA патчей ревью (финальный HEAD):** `a7858f897f54981d43a0c367adf2bd713b4b5aeb` и `c93d1d0` (docs README/telegram + fix листбокса «Авто» при повторной отметке канала и проверка S24). Продуктовый код панели изменён только watcher `draft.channels`; остальное идентично основному SHA.
- **Рабочее дерево на прогонах:** чистое (`git status --porcelain` пуст; UI-раннер зафиксировал пустой статус в `results.json`).
- **Дата прогонов:** 2026-12-24.
- **Идентификатор UI-прогона:** `tests/acceptance/ui/run-20261224-221019` (25 проверок, до патчей) и финальный `tests/acceptance/ui/run-20261224-225232` (26 проверок, после патчей; вне Git).
- **Идентификатор PostgreSQL-прогона:** `artifacts/performance/d3e78bc4-3e09-4ac5-a72c-c5975993f8e0` (вне Git).
- **Идентификатор операторского прогона:** `_bmad-output/implementation-artifacts/story-11-1-test-email-operator/run-20261224-221347` (вне Git).
- **Идентификатор egress-прогона:** `_bmad-output/implementation-artifacts/story-84-7-egress-isolation/run-20261224-221204` (вне Git).
- Подробный журнал: [`execution-record.md`](execution-record.md).

## Версии окружения

| Компонент | Версия |
|---|---|
| ОС | Windows 11 Pro |
| .NET SDK | 11.0.100 (target проектов `net10.0`) |
| Docker Engine / Compose | 29.8.2 / v5.6.0 (Linux containers) |
| Python | 3.11.15 (базовый) / 3.14.5 (venv приёмки UI и pytest) |
| playwright / pytest / jsonschema | 1.66.1 / 9.2.0 / 4.26.0 |
| Браузер приёмки | системный Chrome 159.0.8154.113, headless (`channel="chrome"`) |
| Вендор панели | Vue 3.5.48, Pico CSS 2.1.1, Caddy 2.10.2-alpine |

SHA256 вендорных файлов (перенесены в `src/PackCall.Ui/vendor/` без изменений,
совпадают с evidence эпика 116):

- `src/PackCall.Ui/vendor/vue.global.prod.js`: `9cbaaaee9dbf12051365b6564302bf263ba9bb1779a00ec4947e70e4521fde8e`
- `src/PackCall.Ui/vendor/pico.min.css`: `fbc9a63fc9fc9f72d12fd7fc9806e11fa9f77ae4f9cad146b27003a1119ba3db`

## Итог

- Сквозная приёмка UI: **26 из 26 проверок зелёные**, статус `passed`
  (S00–S24, включая S23 обрыва каталога операторов и S24 сброса оператора на «Авто»
  при повторной отметке канала; S12/S13 в конце прогона). Финальный прогон lead —
  `run-20261224-225232` на коммите патчей `a7858f8`.
- **OKR-1: 15/15** пар метода и пути из API.md сопоставлены запросам панели;
  `GET /api/operators` — дополнительная операция, не заменяющая ни одну из 15.
  Запросов к `/api/recipients` — 0, внешних запросов браузера — 0, прямых обращений
  к БД и реальных отправок нет (стенд `test`, эмуляторы Email и Telegram).
- PostgreSQL-набор .NET: **810 тестов, 0 пропусков** (включая новый
  `OperatorsApiPostgresTests.OperatorsApiReturnsOnlyEnabledCatalogRoutes`);
  SDK-контейнер операторского прогона: те же 810/810.
- Локальные проверки: сборка Release — 0 ошибок/0 предупреждений; UTF-8 — 212 файлов;
  CI unittest — 21 тест; operators unittest — 14 тестов; offline pytest — 79 тестов
  (158 с подтестами), 0 пропусков; четыре Docker-образа собраны.
- Compose: `config` test-файла без env-файла валиден (7 сервисов, internal default,
  edge только у api/ui, стабильные 127.0.0.1:8080/8081); prod с env-шаблоном и
  `POSTGRES_PASSWORD` валиден (5 сервисов, Telegram выключен); prod без
  `POSTGRES_PASSWORD` отказывает; preflight обеих конфигураций зелёный.
- `config_matrix.py`: матрица TEST_SIMULATE_ERRORS, порты 0, prod выключенный/включённый
  через `TELEGRAM_ENABLED`, VS-паритет (test-файл + override + `.g.yml` против CLI)
  и отсутствие двойной публикации 8080 — PASS.
- `operators/run.py`: один полный профиль — оба Email, SDK-тесты, privacy/alternate,
  маркер-сценарии, негатив prod без пароля — passed.
- `prod_compose.py`: изолированный prod-проект, маркер/подтверждение, отказ Worker
  без секретов до захвата, гейт test-проекта против prod-БД — PASS (после исправления
  harness `602c15c`).
- `egress_isolation.py`: internal/edge на новых файлах, ноль запросов к внешнему
  приёмнику, положительный контроль — passed.
- Telegram: probe, 4 unittest эмулятора, `mixed.py` — 5 сценариев PASS на одном
  test-файле.
- OpenAPI baseline перегенерирован с живого Development-хоста; дифф аддитивный
  (40 строк: путь `/api/operators`, схема `OperatorResponse`, тег Operators).
- Пропуски и ограничения перечислены в [`execution-record.md`](execution-record.md#пропуски-и-ограничения).

## Демо-стенд после верификации

- Проект `packcall-demo` поднят одним файлом `docker-compose.test.yml` со стабильными
  портами: панель `http://127.0.0.1:8081`, API `http://127.0.0.1:8090`
  (`PACKCALL_API_PORT=8090`, `PACKCALL_UI_PORT=8081`; порт 8080 на машине занят
  посторонним сервисом searxng и не использовался).
- Демо-данные засеяны UTF-8 скриптом вне репозитория: контакты «Анна Ким» (email+telegram)
  и «Борис Леонов» (email); кампании «Демо-рассылка» (Completed, 2 контакта / 3 отправки /
  1 пропуск), «Телеграм-рассылка» (Completed), «Черновик для правок» (Draft).
- Вечный чат эмулятора `900001` в демо не используется: все запущенные кампании завершаются.
  Причина зависшей кампании прошлого демо — спец-чат `900001` (вечный `429`), не дефект продукта.
- `GET /api/operators` через прокси панели отдаёт включённые пары (EmailMockAgnostic,
  EmailMockAgnosticHttp, telegram-bot) — источник листбокса.
- Остановка: `docker compose -p packcall-demo -f docker-compose.test.yml down --volumes`.

## Воспроизведение

```powershell
# из корня репозитория на коммите 86b74c5531d88b0ddd4226189851b9317f4f74fc
# (финальные гейты и prod_compose — на 602c15c7305c975fe16cd02f8b6ece7b22bb12be)
py -3.14 -m venv $HOME/.venvs/packcall-ui
& "$HOME/.venvs/packcall-ui/Scripts/python.exe" -m pip install -r tests/acceptance/ui/requirements.txt
& "$HOME/.venvs/packcall-ui/Scripts/python.exe" tests/acceptance/ui/run.py
dotnet build PackCall.slnx -c Release
python scripts/ci/check_utf8_sources.py
python -m unittest discover -s tests/tools/ci -p "test_*.py" -v
python -m unittest discover -s tests/tools/operators -p "test_*.py" -v
python scripts/performance/postgres_tests.py
& "$HOME/.venvs/packcall-ui/Scripts/python.exe" -m pytest tests/tools/performance -q --junitxml=artifacts/python-offline.xml
& "$HOME/.venvs/packcall-ui/Scripts/python.exe" scripts/ci/check_junit.py --forbid-skipped artifacts/python-offline.xml
docker build -f src/PackCall.Api/Dockerfile -t packcall-api .
docker build -f src/PackCall.Worker/Dockerfile -t packcall-worker .
docker build -f src/PackCall.Migrator/Dockerfile -t packcall-migrator .
docker build -f tests/Emulators/Email/Dockerfile -t packcall-test-email-operator tests/Emulators/Email
docker compose -f docker-compose.test.yml config --quiet
$env:POSTGRES_PASSWORD='packcall'
docker compose --env-file docker-compose.env -f docker-compose.prod.yml config --quiet
Remove-Item Env:POSTGRES_PASSWORD
python tests/acceptance/operators/preflight.py -f docker-compose.test.yml
python tests/acceptance/operators/config_matrix.py
python tests/acceptance/operators/run.py
python tests/acceptance/operators/prod_compose.py
python tests/acceptance/operators/egress_isolation.py
# Telegram-стенд (порты 0, если 8080 занят посторонним сервисом):
$env:DOCKER_REGISTRY='packcall-telegram-local/'; $env:TELEGRAM_MOCK_PROFILE='free'
$env:PACKCALL_API_PORT='0'; $env:PACKCALL_UI_PORT='0'
docker compose -p packcall-telegram-local -f docker-compose.test.yml up --build -d --wait
docker compose -p packcall-telegram-local -f docker-compose.test.yml exec -T packcall.test-telegram python -B /tests/acceptance/telegram/probe.py
docker compose -p packcall-telegram-local -f docker-compose.test.yml exec -T packcall.test-telegram python -B -m unittest discover -s /tests/acceptance/telegram
python -B tests/acceptance/telegram/mixed.py packcall-telegram-local
docker compose -p packcall-telegram-local -f docker-compose.test.yml down --volumes
```

Инструкции панели — [`src/PackCall.Ui/README.md`](../../../src/PackCall.Ui/README.md),
приёмка — [`tests/acceptance/ui/README.md`](../../../tests/acceptance/ui/README.md),
решение о двух файлах — [`ADR 0010`](../../adr/0010-two-compose-files.md).
