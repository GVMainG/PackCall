# Execution record — правки панели 116

Дата: 2026-12-24. Ветка `116-ui-revisions`. Правила — [`docs/EVIDENCE.md`](../../EVIDENCE.md).
Сводка — [`README.md`](README.md).

## Коммиты

| SHA | Содержание |
|---|---|
| `86b74c5531d88b0ddd4226189851b9317f4f74fc` | Реализация плана: листбокс операторов, GET /api/operators, два самодостаточных compose-файла, стабильные порты, перенос ui в src/PackCall.Ui, ADR 0010, обновлённые приёмка и документы (закоммичен lead после STOP владельца). |
| `602c15c7305c975fe16cd02f8b6ece7b22bb12be` | Исправление harness `prod_compose.py`: переключение test/prod-топологии в одном проекте через `down`+`up` вместо `--force-recreate` (ожидания сценария не менялись). |
| `133761f1bcd990f619959794285a3fd4d96435cc` | Гигиена harness `prod_compose.py`: finally останавливает все сервисы через test-файл, эмуляторы финального сценария не остаются запущенными. Повторный прогон — PASS. |
| `c93d1d0` | Патч ревью (docs): TEST_SIMULATE_ERRORS добавлен в unset сниппетов README; telegram-сниппет получил порты 0 и предупреждение о стабильных портах. |
| `a7858f897f54981d43a0c367adf2bd713b4b5aeb` | Патч ревью (fix): watcher `draft.channels` сбрасывает оператора вновь отмеченного канала на «Авто» (повторная отметка не воскрешает прежний выбор); проверка S24 в UI-приёмке. Финальный HEAD. |

Базовая ревизия плана: `92300396e0eb136998db4d1ebb1ef297054bcd75` (ветка `gv`).
Продуктовый код (src/, compose-файлы, панель) на обоих SHA идентичен; отличие —
только тестовый harness `tests/acceptance/operators/prod_compose.py`.

## Хронология

1. Реализация по Code Map плана на рабочем дереве от `92300396`: контроллер
   `OperatorsController` + record `OperatorResponse`, интеграционный тест
   `OperatorsApiPostgresTests`, `git mv ui src/PackCall.Ui`, листбоксы в `app.js`
   (`operatorCatalog`, `loadOperators()` с seq-защитой, watcher инициализации «Авто»,
   ошибка каталога с повтором и сохранением списка), два compose-файла, env-шаблон,
   override только для VS, dcproj, ADR 0010, удаление шести старых файлов,
   обновление приёмочных наборов и документов.
2. Промежуточная верификация до STOP: build Release 0/0; UTF-8; CI/operators unittest;
   postgres_tests 810/810 (прогон `5ccd6bbf-87ef-4e10-909d-ed7e1047519a`, незакоммиченное
   дерево с тем же содержимым); pytest 79+79; 4 образа; Telegram-приёмка на новом
   test-файле (probe, 4 unittest, mixed 5/5); OpenAPI перегенерирован; UI-прогон
   S00–S10. Первый egress-прогон упал из-за столкновения двух параллельных
   `docker compose build` в BuildKit (`context canceled`) — не дефект кода.
3. STOP владельца (оспаривался объём правок тестов): прогоны остановлены, UI-раннер
   убит после S10, стенд `packcall-ui-f20a64a6` остался запущенным (teardown не
   выполнился). Отчёт lead; новых коммитов и удалений не выполнялось.
4. Владелец выбрал вариант «оставить два compose-файла и новые тесты». Lead закоммитил
   реализацию как `86b74c55` в ветку `116-ui-revisions` и возобновил работу.
5. Зависший стенд `packcall-ui-f20a64a6` удалён (`down --volumes`, том
   `packcall-ui-f20a64a6_packcall-postgres-data` удалён).
6. Полный UI-прогон на чистом дереве `86b74c55`: **25/25 passed**,
   run `tests/acceptance/ui/run-20261224-221019`, OKR-1 15/15, recipients 0, внешних 0,
   Chrome 159.0.8154.113, `failed_attempts=1` (S07), `ui_after_restart=http://127.0.0.1:32826`
   (порты 0: новый эфемерный порт после повторного up, API жив).
7. `egress_isolation.py` без параллельных сборок: **passed**, проект
   `packcall-egress-f3c7eb`, run `run-20261224-221204` (REQ11-merged-config,
   INV3-positive-control, REQ10-normal-test, REQ10-egress-blocked).
8. `config_matrix.py`: **PASS** (матрица TEST_SIMULATE_ERRORS, порты 0, prod
   выключенный/включённый, негатив без POSTGRES_PASSWORD, standalone-стражи,
   VS-паритет debug/release `.g.yml`, одна публикация 8080).
9. `operators/run.py`: **passed**, run `run-20261224-221347`
   (CFG-prod-password-required, CFG11-02-prod-unavailable, full; SDK-контейнер
   810/810, 0 notExecuted; privacy/alternate и маркер-сценарии зелёные).
10. `prod_compose.py` — первый прогон упал на финальном сценарии:
    `up --force-recreate` при переключении проекта с prod-файла на test-файл не смог
    пересоздать internal-сеть default с ещё живым ui-эндпоинтом prod-проекта
    (`network has active endpoints`). Это ограничение Compose при смене топологии
    файлов в одном проекте, не дефект продукта: в штатном развёртывании test и prod —
    разные имена проектов (ADR 0009/0010). Исправление harness (`602c15c`): `down`
    (том с prod-маркером сохраняется) + `up --no-build`; все утверждения сценария
    сохранены. Повторный прогон: **PASS**.
11. Гигиена harness (`133761f`): `prod_compose.py` в finally останавливал только
    prod-состав сервисов, оставляя эмуляторы test-топологии запущенными; остановка
    переведена на test-файл (надмножество). Повторный прогон — **PASS**, контейнеры
    не остаются.
12. Финальные гейты на чистом дереве `602c15c`: postgres_tests **810/810, 0 пропусков**
    (run `d3e78bc4-3e09-4ac5-a72c-c5975993f8e0`); Telegram-приёмка повторно
    (probe PASS, 4 unittest OK, mixed 5/5, стенд удалён `down --volumes`);
    4 Docker-образа собраны; `compose config` test без env-файла и prod с
    env-шаблоном + `POSTGRES_PASSWORD` валидны; prod без пароля отказывает (exit 1);
    preflight обеих конфигураций зелёный. Offline-гейты (UTF-8 212, CI 21,
    operators 14, pytest 79+79/158 без пропусков, build Release 0/0) выполнены
    на чистом дереве `86b74c55`.
13. Независимая верификация lead на `c9dc5a7`: build 0/0, UTF-8 212, CI 21, operators 14,
    pytest 79+79/158, compose config test/prod (prod без пароля отказывает, токен только
    Worker), postgres_tests **810/810** (run `4faea9f3-6192-453b-b728-e01ed44b46a0`),
    UI-приёмка **25/25** (run `run-20261224-223140`, OKR-1 15/15), egress passed
    (`packcall-egress-18b9c9`), config_matrix PASS.
14. Quick-ревью: 6 находок. Патчи `c93d1d0`+`a7858f8` (unset TEST_SIMULATE_ERRORS,
    telegram-порты 0, сброс «Авто» при повторной отметке канала + S24). Отклонены:
    неточность текста матрицы M3 (409 вместо 400, дефекта кода нет) и dotenv-блок
    lifecycle (переходные TEST_* допустимы для прямых хостов). Отложено: аннотация
    ticket-документов эпика о замене ручного ввода листбоксом (workflow запрещает
    запись ticket-файлов; принадлежит PO/github-sync).
15. Повторная верификация lead после патчей на `a7858f8`: build 0/0, UTF-8 212,
    operators 14, node --check app.js OK, UI-приёмка **26/26**
    (run `run-20261224-225232`, OKR-1 15/15, recipients 0, внешних 0, S24 passed).
16. Демо-стенд `packcall-demo` поднят lead одним test-файлом на стабильных портах
    8090 (API) / 8081 (панель); UTF-8 данные с завершающимися кампаниями;
    «Демо-рассылка» Completed (2 контакта / 3 отправки / 1 пропуск), листбокс-источник
    через прокси отдаёт 3 включённых операторов. Вечный чат 900001 в демо не используется.

## Перегенерация OpenAPI

Выполнена до STOP на содержимом, идентичном `86b74c55`: одноразовый контейнер
`packcall-openapi` из образа API тестового стенда с `ASPNETCORE_ENVIRONMENT=Development`,
`ASPNETCORE_HTTP_PORTS=18080`, подключённый к сетям default+edge стенда
(`packcall-telegram-local`), порт `127.0.0.1:18080`. Схема получена с
`http://localhost:18080/openapi/v1.json` (совпадает с `servers[0].url` baseline).
Дифф `git diff --no-index` — **40 строк, только добавления**: путь `/api/operators`
(tag Operators, 200 → массив `OperatorResponse`), схема `OperatorResponse`
(required channel/name), тег Operators. Breaking changes нет. Дифф сохранён в
`artifacts/openapi-116.diff` (вне Git), baseline обновлён. Контейнер удалён.

## Результаты UI-прогона (run-20261224-221019)

| Проверка | Статус |
|---|---|
| S00-config (7 сервисов, edge у api/ui, порты 0 проекта и стабильные 8080/8081 по умолчанию, prod-вариант, отказ prod без пароля) | passed |
| S01-tracing-proxy | passed |
| S02-contacts | passed |
| S03-draft-selection (опции листбоксов из GET /api/operators, «Авто», errors.operators) | passed |
| S04-snapshot | passed |
| S05a-draft-edit | passed |
| S05b-edit-conflict | passed |
| S06-start-delivery | passed |
| S07-sent-failed (failed_attempts=1) | passed |
| S08-pause-resume (чат 900001 — приёмка, не демо) | passed |
| S09-delete-clamp | passed |
| S10-failures | passed |
| S11-keyboard-themes (листбокс досягаем Tab, выбор стрелками) | passed |
| S12-stop-ui (порты 0: новый эфемерный порт, API жив) | passed |
| S13-okr1 (15/15 + GET /api/operators, recipients 0, внешних 0) | passed |
| S14-zero-deliveries | passed |
| S15-contact-errors | passed |
| S16-operator-pair-removed (select_option) | passed |
| S17-empty-page | passed |
| S18-list-row | passed |
| S19-stub-forming | passed |
| S20-stub-empty-address | passed |
| S21-stub-unknown-channel | passed |
| S22-stale-deliveries | passed |
| S23-operator-catalog (обрыв каталога: ошибка с повтором, ввод сохранён, список не пустеет) | passed |
| S24-operator-recheck-auto (повторная отметка канала сбрасывает оператора на «Авто», пара не входит в POST) | passed |

## Пропуски и ограничения

- **Демо-стенд** поднят lead после верификации на стабильных портах 8090 (API) /
  8081 (панель): `127.0.0.1:8080` на машине владельца занят посторонним контейнером
  `searxng` (не тронут), поэтому демо использует `PACKCALL_API_PORT=8090`.
  Приёмочные прогоны используют порты 0 и от конфликта не зависят.
- **Постоянство стабильных портов** подтверждено config-утверждениями (S00,
  config_matrix: published 8080/8081 по умолчанию) и механизмом `PACKCALL_*_PORT`;
  живой перезапуск на стабильных портах проверяется демо-стендом lead (S12 в режиме
  портов 0 проверяет закрытие порта UI и живость API).
- **Visual Studio** сам не запускался: VS-паритет config_matrix сверяет существующие
  `obj/Docker/docker-compose.vs.{debug,release}.g.yml` (сгенерированы ранее) против
  CLI test-файл+override после нормализации; двойной публикации 8080 нет.
- **Исторические исполняемые скрипты** (`live_check.py`, `replay-compose.py`,
  `readme-smoke.sh`, `finalize_evidence.py`, `build_inventory.py` и т.п.) ссылаются
  на удалённые compose-файлы и не перезапускаются; по политике EVIDENCE исторические
  evidence/research не переписываются.
- **Первый egress-прогон** до STOP упал из-за столкновения двух параллельных
  BuildKit-сборок (`context canceled`); повторён последовательно — passed.
- **Первый prod_compose-прогон** упал на механизме `--force-recreate` при смене
  топологии файлов в одном проекте; harness исправлен (`602c15c`), ожидания не
  менялись, повторный прогон зелёный.
- Серена MCP в сеансе реализации недоступна (только osengine MCP); навигация и
  правки выполнены read/grep/edit-инструментами.
- Пользовательские контейнеры `searxng` и `omniroute` не затрагивались.
- Стенды приёмки удалены (`down` без `-v`); тома прогонов сохранены по политике
  приёмки (`packcall-b11-full-a25264`, `packcall-b11-prod-*`, `packcall-egress-f3c7eb`
  и др.) и доступны для инспекции; запущенных контейнеров PackCall не осталось.
