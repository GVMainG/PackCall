# Полная верификация и прогон 10k — 25.12.2026

Ветка `116-ui-revisions`. Запрос владельца: пройти все тесты после рефакторинга compose
(ADR 0010) и выполнить нагрузочный прогон на 10 000 адресатов. Правила — [`docs/EVIDENCE.md`](../../EVIDENCE.md).
Предыдущая верификация правок — [`execution-record.md`](execution-record.md) (24.12.2026, не переписывается).

## Коммиты прогонов

| Полный SHA | Что выполнено на этом содержимом |
|---|---|
| `fe9f149d0da20d3192c7795cdcde479efc28dd12` | Сборка Release, офлайн-гейты, postgres_tests, UI-приёмка, operators run.py, config_matrix, precedence, prod_compose, preflight; первая попытка retention (упала, см. ниже). Дерево чистое. |
| `b2dd55ea8de966fd094c77c062a66e52f8740fad` | Правка retention.py одной строкой; повтор retention, operator_contract, privacy, egress_isolation, telegram-приёмка, W22 inprocess/http + verify, late_http, shutdown, SM-6 A/B/C, первая попытка lifecycle (упала: старый том и кампания без оператора). Дерево чистое. |
| `cac3babcdd0c62e9b4f2fe476dfc571cef56e546` | Правка lifecycle.py; повтор lifecycle-набора, measurements, node --check, прогон 10k. Дерево чистое, кроме повторного lifecycle-прогона: он выполнен с незакоммиченной правкой `tests/acceptance/workers/lifecycle/lifecycle.py`, дословно совпадающей с коммитом `cac3bab` (других отличий дерева не было). |

Базовая ревизия сравнения: `92300396e0eb136998db4d1ebb1ef297054bcd75` (ветка `gv`).

## Версия окружения

- Хост: Windows, .NET SDK `11.0.100` (`dotnet --version`, `global.json` отсутствует), Node `v24.15.0`.
- Python приёмки: `C:\Users\GV\.venvs\packcall-ui\Scripts\python.exe`, Python `3.14.5` (playwright, pytest, jsonschema).
- Python contract/privacy: `_bmad-output/implementation-artifacts/story-11-1-test-email-operator/venv/Scripts/python.exe`.
- Docker Engine `29.8.2`, Docker Compose `5.6.0`, образ БД `postgres:18.6-alpine3.24`.
- SDK-контейнер .NET-тестов: `mcr.microsoft.com/dotnet/sdk:10.0`.
- Браузер UI-приёмки: Chrome `159.0.8154.113` (channel, headless).
- Docker Desktop перед прогоном был остановлен; движок поднят штатным запуском приложения.

## Результаты

Все команды выполнялись из корня репозитория. `python` ниже — venv приёмки, если не указано иное.

| Набор | Команда | Итог | Идентификатор прогона |
|---|---|---|---|
| Сборка | `dotnet build PackCall.slnx -c Release` | 0 ошибок, 0 предупреждений | — |
| UTF-8 | `python scripts/ci/check_utf8_sources.py` | 212 файлов | `artifacts/verify-20261225/utf8.txt` |
| CI unittest | `python -m unittest discover -s tests/tools/ci -p "test_*.py"` | 21 OK | `artifacts/verify-20261225/ci.txt` |
| operators unittest | `python -m unittest discover -s tests/tools/operators -p "test_*.py"` | 14 OK (включая проверку отсутствия удалённых compose-файлов) | `artifacts/verify-20261225/operators.txt` |
| pytest offline | `python -m pytest tests/tools/performance -q --junitxml=artifacts/verify-20261225/python-offline.xml` | 79 + 79 subtests | `artifacts/verify-20261225/python-offline.xml` |
| check_junit | `python scripts/ci/check_junit.py --forbid-skipped artifacts/verify-20261225/python-offline.xml` | 158 выполнено, 0 пропусков | — |
| .NET на PostgreSQL | `python scripts/performance/postgres_tests.py` | **810/810, 0 пропусков**, 1 м 23 с | `700ed8ed-e9cc-4bd2-a281-19c3191d1c62`, TRX `artifacts/performance/<id>/full.trx` |
| UI-приёмка | `python tests/acceptance/ui/run.py` | **26/26 passed**, OKR-1, recipients 0, внешних 0 | `tests/acceptance/ui/run-20261225-105753` |
| operators run | `$env:PACKCALL_ENVIRONMENT='test'; python tests/acceptance/operators/run.py` | passed (CFG-prod-password-required, CFG11-02-prod-unavailable, full) | `run-20261225-105941` |
| config_matrix | `python tests/acceptance/operators/config_matrix.py` | passed | `artifacts/verify-20261225/config_matrix.txt` |
| precedence | `python tests/acceptance/operators/precedence.py` | passed | `artifacts/verify-20261225/precedence.txt` |
| prod_compose | `python tests/acceptance/operators/prod_compose.py` | passed | `artifacts/verify-20261225/prod_compose.txt` |
| retention | `python tests/acceptance/operators/retention.py` | упал → правка `b2dd55e` → PASS | `artifacts/verify-20261225/retention.txt` |
| preflight | `python tests/acceptance/operators/preflight.py --env-file tests/acceptance/operators/acceptance.env -p packcall-b11-config -f docker-compose.test.yml` | passed | `artifacts/verify-20261225/preflight.txt` |
| operator_contract | venv операторов: `python tests/acceptance/operators/operator_contract.py` | passed | `artifacts/verify-20261225/operator_contract.txt` |
| privacy | venv операторов: `python tests/acceptance/operators/privacy.py` | passed | `artifacts/verify-20261225/privacy.txt` |
| egress_isolation | `python tests/acceptance/operators/egress_isolation.py` | passed | `artifacts/verify-20261225/egress.txt` |
| telegram | сниппет `tests/acceptance/telegram/README.md` (проект `packcall-telegram-local`, порты 0): up --build --wait, probe free, unittest, `python -B tests/acceptance/telegram/mixed.py packcall-telegram-local`, probe paid, down --volumes | probe free/paid OK, 4 unittest OK, mixed 5/5 | `artifacts/verify-20261225/tg-*.txt` |
| W22 inprocess | сниппет `tests/acceptance/workers/coordination/README.md`: run.py + verify.py, `W22_OUTPUT=.../w22-inprocess` | passed | `artifacts/verify-20261225/w22-inprocess-*.txt` |
| W22 http | то же с `TEST_SENDER_MODE=http`, `TEST_OPERATOR_URL=http://operator:8000`, `W22_OUTPUT=.../w22-http` | passed | `artifacts/verify-20261225/w22-http-*.txt` |
| late_http / shutdown | `python tests/acceptance/operators/late_http.py`; `python tests/acceptance/operators/shutdown.py` | passed | `artifacts/verify-20261225/late_http.txt`, `shutdown.txt` |
| SM-6 A | `python tests/acceptance/workers/sm6/run.py` | passed (5 веток) | `artifacts/acceptance/sm6-a/fd647c420fd2` |
| SM-6 B/C | `python tests/acceptance/workers/sm6/run_bc.py` | passed | `artifacts/acceptance/sm6-bc/7c6fb93b08e1` |
| lifecycle | последовательность `tests/acceptance/workers/lifecycle/README.md` на `docker-compose.test.yml` (проект `packcall-w21`, порты 0, credentials packcall, сид 1000) | configuration, lifecycle, shutdown-probes, images, compose-failure passed; **startup упал** (скрытый дефект, ниже) | `artifacts/verify-20261225/w21-*.txt` |
| measurements | `python tests/acceptance/measurements/<s>.py` для crash_smoke, control_smoke, postgres_repeat, resource_smoke, two_worker_crash, stall_smoke | 6/6 passed | `artifacts/verify-20261225/meas-*.txt` |
| Синтаксис панели | `node --check src/PackCall.Ui/app.js` | OK | — |
| Прогон 10k | `python artifacts/verify-20261225/load10k.py` (копия сценария — [`load10k.py`](load10k.py), env — [`load10k.env`](load10k.env)) | **PASS** | кампания `cc05b3fb-ac93-4211-8305-6aa0fd0a0a3d`, отчёт `artifacts/verify-20261225/load10k.json` |

## Правки harness после рефакторинга

Рефакторинг compose оставил два устаревших harness'а. Обе правки проверены повторным прогоном.

1. `b2dd55e` — `tests/acceptance/operators/retention.py` искал проект `packcall-b11-local-http-*`.
   Новый run.py после слияния режимов создаёт только `packcall-b11-full-*`. Префикс заменён одной строкой.
2. `cac3bab` — `tests/acceptance/workers/lifecycle/lifecycle.py` создавал кампанию без пары оператора.
   Тестовый файл включает два email-модуля, API отвечает 400 без явного выбора. Добавлен явный
   `operators=[{channel: email, name: EmailMockAgnostic}]` (inprocess, исходная семантика набора).

## Скрытый дефект SchemaGate (не последствие рефакторинга)

`startup.py` падает на сценарии «недоступная БД» (строка 39): контейнер `w21-unavailable-api`
завершается с кодом 1 вместо ожидания. Причина: EF Core (NpgsqlExecutionStrategy) оборачивает
transient `NpgsqlException` в `InvalidOperationException` («An exception has been raised that is
likely due to a transient failure»), а catch-фильтр `SchemaGate.StartingAsync` ловит только
`NpgsqlException or TimeoutException`. Хост завершается сразу вместо предусмотренного ожидания 60 с.

- Файлы `src/PackCall.Infrastructure/Hosting/SchemaGate.cs`, `EnvironmentMarker.cs` и
  `tests/acceptance/workers/lifecycle/startup.py` идентичны базе `gv` (`git diff gv..HEAD` пуст).
  Дефект существовал до рефакторинга compose.
- Сценарии startup.py после точки падения (неизвестная миграция, отмена Migrator под блокировкой,
  полный timeout пустой схемы) не выполнены.
- Журнал: `docker logs w21-unavailable-api` (контейнер сохранён), копия — `artifacts/verify-20261225/w21-startup-2.txt`.
- Решение об исправлении фильтра catch оставлено за владельцем.

## Прогон 10k

Стенд `packcall-10k` из `docker-compose.test.yml` (порты 0, профиль эмулятора free,
`TEST_SIMULATE_ERRORS=false`). Сид: `scripts/performance/sql/seed.sql` с `count=10000` (email)
плюс SQL-вставка telegram-каналов (уникальные chat ID 100000001…100010000, вне специальных чатов
эмулятора). Кампания создана через API: `selection=all`, каналы email+telegram, явный оператор
`EmailMockAgnosticHttp`. Старт через `POST /api/campaigns/{id}/start`, опрос карточки каждые 10 с.

Итог (сводка из `artifacts/verify-20261225/load10k.json`):

```json
{
  "contacts": 10000,
  "formation": {"selectedContactCount": 10000, "createdDeliveryCount": 20000, "skippedDeliveryCount": 0},
  "deliveries": {"total": 20000, "sent": 20000, "failed": 0, "waiting": 0, "inProgress": 0},
  "status": "Completed",
  "elapsed_seconds": 360.9,
  "deliveries_per_second": 55.4,
  "result": "PASS"
}
```

20 000 доставок (10 000 email + 10 000 telegram) приняты эмуляторами без потерь и отказов.
Темп ограничен квотой Telegram free 30 сообщений/с; Worker выдерживает её точно.
Стенд удалён `down --volumes` после прогона.

## Ограничения и примечания

- Первый запуск postgres_tests упал из-за остановленного Docker Desktop (не дефект кода);
  после запуска движка повтор зелёный.
- Демо-стенд `packcall-demo` пережил перезапуск Docker не полностью: Api и эмуляторы не имеют
  restart-политики и остались остановленными. Они дозапущены `up -d --no-build`; панель и API
  отвечают (8081/8090). Пользовательские `searxng` и `omniroute` не затрагивались.
- Старый том `packcall-w21_packcall-postgres-data` от прогона ноября удалён: схема несовместима
  с текущей сборкой (Worker падал на EnvironmentMarker), сид отказывал `performance_database_not_empty`.
  Том — тестовый артефакт прошлой приёмки, её evidence зафиксирован в `docs/evidence/necessity-audit/`.
- Сырые журналы всех прогонов — вне Git, в `artifacts/verify-20261225/`; команды и сводки выше.
- Живая Telegram-проверка с реальным токеном не выполнялась (вне изолированной приёмки).

## Вывод

Рефакторинг compose не сломал продуктовые тесты: .NET 810/810, UI 26/26, все compose-наборы
зелёные. Устаревшими оказались только два harness'а (retention, lifecycle) — исправлены и
перепроверены. Прогон 10k подтвердил работу нового тестового стенда под нагрузкой.
Единственный незакрытый пункт — скрытый дефект SchemaGate, существовавший до рефакторинга.
