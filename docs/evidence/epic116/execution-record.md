# Журнал проверок эпика 116

Commit SHA: `38dd6ed24a04e3aca6ff3e71d1260296787db6ff`. Дерево чистое. Дата: 2026-12-24.
Версии окружения — в [README](README.md#версии-окружения).

## Сквозная приёмка UI

Команда: `python tests/acceptance/ui/run.py` (venv с `playwright==1.66.1`, системный Chrome headless).
Прогон: `tests/acceptance/ui/run-20261224-195503` (вне Git): `results.json`, `commands.jsonl`,
`acceptance.env`. Стенд: уникальный проект `packcall-ui-*`, base+test+test-http+test-telegram+ui,
чистый том, `TEST_SIMULATE_ERRORS=true`; teardown `down --volumes` выполнен раннером.

| Проверка | Результат | Что подтверждает |
|---|---|---|
| S00-config | passed | конфигурации с UI и без; prod с `PACKCALL_UI_NETWORK=default`; отказ без неё; test-изоляция и эмуляторы |
| S01-tracing-proxy | passed | список кампаний через прокси; метод/путь/query/тело/статус/Content-Type/Location; 404 не HTML 200 |
| S02-contacts | passed | создание контактов, постраничный список, актуальная карточка, имя только для чтения, chat ID строкой |
| S03-draft-selection | passed | выборка между страницами по UUID, число выбранных, подсказка `errors.operators`, ручной ввод, 2 контакта / 3 отправки / 1 пропуск |
| S05a-draft-edit | passed | частичный PATCH (только name или только messageText), валидация 400 у поля с сохранением ввода |
| S04-snapshot | passed | замена адреса с перечислением убираемых, снимок доставки сохранён |
| S06-start-delivery | passed | подтверждение с итогами, «Отмена» без запроса, фактический ответ, счётчики и полоса, детали отправки и техполя |
| S05b-edit-conflict | passed | 409 PATCH: перечитывание карточки, несохранённый текст для копирования |
| S07-sent-failed | passed | Sent и Failed на email с simulate_errors; Failed получен с 1-й попытки (`failed_attempts=1`, лимит 5) |
| S08-pause-resume | passed | длинная кампания (чат 900001): пауза с пояснением, продолжение с оставшимися, отказ удаления 409 |
| S09-delete-clamp | passed | удаление 204 → список; удаление последней записи страницы → существующая страница |
| S10-failures | passed | 404, обрыв чтения без подмены данных, «результат неизвестен» без автоповтора, двойное нажатие, запоздалый ответ |
| S11-keyboard-themes | passed | Tab/Enter и стрелки радиогруппы, 375/1280 px, обе темы, без горизонтальной прокрутки, ввод сохраняется, фокус после диалога |
| S12-stop-ui | passed | `stop packcall.ui` закрывает только порт UI, API доступен; повторный старт поднимает панель |
| S13-okr1 | passed | OKR-1 15/15, recipients 0, внешних запросов 0 |

### OKR-1 — сопоставленные пары (15/15)

`GET /api/campaigns`, `GET /api/campaigns/{id}`, `GET /api/campaigns/{id}/deliveries`,
`GET /api/deliveries/{id}`, `GET /api/channels`, `GET /api/contacts`, `GET /api/contacts/{id}`,
`POST /api/contacts`, `PATCH /api/contacts/{id}`, `POST /api/campaigns`, `PATCH /api/campaigns/{id}`,
`POST /api/campaigns/{id}/start`, `POST /api/campaigns/{id}/pause`, `POST /api/campaigns/{id}/resume`,
`DELETE /api/campaigns/{id}`.

Запросы к `/api/recipients`: 0. Внешние запросы браузера: 0 (вендор локальный).
Предметные операции — только через HTTP API; у панели нет строки подключения БД и токенов
(конфигурация `packcall.ui` без environment, S00). Реальных отправок нет: стенд `test`,
оба Email-модуля и Telegram fake (S00).

## Локальные проверки README (тот же коммит)

| Команда | Результат |
|---|---|
| `dotnet build PackCall.slnx -c Release` | успешно, 0 ошибок, 0 предупреждений |
| `python scripts/ci/check_utf8_sources.py` | OK: 209 файлов strict UTF-8, без U+FFFD |
| `python -m unittest discover -s tests/tools/ci -p "test_*.py" -v` | 21 тест, OK |
| `python scripts/performance/postgres_tests.py` | 809 тестов, 0 пропусков; TRX `artifacts/performance/8a003fbd-8b9b-4f9f-a297-3add60b4837d/full.trx`, `check_trx --forbid-skipped` OK |
| `python -m pytest tests/tools/performance -q --junitxml=artifacts/python-offline.xml` | 79 passed + 79 subtests |
| `python scripts/ci/check_junit.py --forbid-skipped artifacts/python-offline.xml` | OK: 158 выполнено, 0 пропущено |
| `docker build` Api / Worker / Migrator / Email-эмулятор | все четыре образа собраны, код 0 |
| Compose config с UI / без UI / prod-варианты | S00: без UI-файла `packcall.ui` отсутствует; prod с `PACKCALL_UI_NETWORK=default` валиден; без неё явный отказ `undefined network edge` |

## Пропуски и ограничения

- Исторические состояния, не создаваемые действующим API, проверены по коду, а не живым
  сценарием: `Forming` с `skippedDeliveryCount=null` («Ещё неизвестно»), пустые `channels`
  старой кампании («Нет данных»), доставка с пустым адресом («Адрес не сохранён»),
  незнакомый канал в ответе контакта (сохраняется формой). API создаёт кампанию синхронно
  в `Draft` и знает только `email`/`telegram`, поэтому живые фикстуры невозможны.
- Регрессия Visual Studio проверена конфигурацией: `docker-compose.dcproj` и
  `launchSettings.json` не изменены, запуск без UI-файла сохраняет прежние сервисы;
  фактический запуск из VS не выполнялся.
- Приёмка prod ограничена проверкой конфигурации (по плану); реальных отправок нет.
- Failed-доставки вероятностны (1% при `simulate_errors`); в этом прогоне Failed получен
  с первой попытки, лимит дополнительных кампаний — 5, число попыток фиксируется в `results.json`.
- .NET SDK машины — 11.0.100 при target `net10.0` (README требует SDK 10; сборка и тесты
  выполняются SDK 11 без замечаний). Python — 3.14.5 (требование 3.11+ выполнено).
- venv приёмки размещён вне репозитория: песочница рабочей копии ограничивает дочерние
  процессы venv внутри дерева (отказ доступа к Docker-каналу); это задокументировано
  в `tests/acceptance/ui/README.md`.
- Сырые артефакты (run-каталоги, TRX, JUnit) хранятся вне Git по правилам EVIDENCE §4;
  в Git — сводка, команды и SHA.
