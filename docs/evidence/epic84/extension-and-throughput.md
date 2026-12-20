# Расширяемость и comparative-замер 50 000 доставок (story 8.6, эпик 84)

- **Дата:** 2026-12-20
- **Статус:** выполнено в объёме решения владельца от 20.12.2026: **comparative-замер 50 000
  доставок, не 1M-сертификация**. Полная сертификация 1M (MEAS-5/#27) отложена владельцем.
- **План:** `_bmad-output/initiative-packcall/tickets/epic-channel-operator-architecture/tickets/story-extension-and-throughput-plan.md`
- **Трассировка:** E08-REQ-25, E08-REQ-26, E08-REQ-27 (объём 50k), E08-REQ-28, INV-1…INV-4.

## 1. Commit SHA

| Роль | SHA |
| --- | --- |
| Baseline (до эпика) | `fa4ff8eb91a99d35973c3360570a8fa45ca8cb1e` |
| Итоговый код продукта эпика (baseline_revision плана) | `587144cefd8c205b74b95c9abb48014831a9d6ee` |
| HEAD замеров и приёмки (продукт идентичен 587144c; добавлены только samples и evidence) | `86c58a17e52730cb63ef91114c0929841656b25d` |
| Проба: worktree HEAD + только новые файлы образцов (канал `probe-demo`) | `fe7b555410dc9add1c0bbcaffecaf44659ca5e5c` |
| Коммиты образцов | `91958d75e8f2dfbdac909bb9dc1db587d530d488`, `d00160a4ea9a16cb892a7f4903e4f751e77fa76a`, `6822830f5c55f37dbc95551a7c1e25dcfc422459`, `fe7b555410dc9add1c0bbcaffecaf44659ca5e5c` |

`git diff 587144c..fe7b5554 -- src` пуст: проба и evidence не меняют продукт. Все прогоны
выполнены на чистом дереве (`manifest.dirty=false`, SM-6 требует чистый checkout).
Драйверы замера HEAD и baseline идентичны: `git diff fa4ff8e..86c58a1 -- scripts/performance` пуст.

## 2. Диагностика прошлого сбоя 1M (2026-11-22)

Артефакты: `artifacts/performance/http-million-20261122*` (коммит `2ead6a4`, dirty-драйвер).

- Сеансы `-http` (`155c5beb`) и `-complete` (`c5af2552`) прерваны на подготовке через
  80,3/82,2 с после старта, до события `ready`. В томах БД обоих сеансов (проверено
  запуском postgres на сохранённых томах): `contacts=1 000 000`, `contact_channels=1 000 000`,
  `campaigns=0`, `deliveries=0` — `seed.sql` закоммичен, формирование кампании не завершилось.
- `campaign_id` в manifest — дефолт шаблона `examples/manifest.json`
  (`00000000-0000-4000-8000-000000000001`), не перезаписан: создание кампании не состоялось.
- `failure.json code=session_failed` — необёрнутое исключение (не `CollectionError`);
  lifecycle-метка `collector_failure` — общий маркер любого исключения в `run.py`
  (пишется в `except`), а не отказ коллекторов: поток коллекторов стартует только после
  `ready`, каталога `samples/` в сеансах нет.
- Тот же продукт (идентичный `source_sha256 d1d8f2a9…`) с SQL-фикстурой кампании
  (сеанс `-sql`, `1d6cd0da`; драйвер позже закоммичен как `fb39b61`) завершил 1M:
  1 000 000 уникальных Sent, 0 Failed, окно processing→draining 1364,5 с.

**Причина:** черновой путь подготовки 1M-кампании в незакоммиченном драйвере, не продукт
и не стенд. **Устранение:** закоммиченный драйвер `fb39b61` (присутствует в HEAD и fa4ff8e);
для 50k используется проверенный путь `small-http` (формирование через API). Исторические
артефакты не переписывались; диагностические контейнеры удалены, тома сохранены.

## 3. Стенд и сопоставимость

Инвентарь: `artifacts/epic84-50k/stand-inventory.json` (записан перед прогонами).

| Параметр | Значение |
| --- | --- |
| CPU / RAM хоста | AMD Ryzen 7 7700 8-Core / 33 346 736 128 B, Windows 11 Pro |
| Docker VM | WSL2, kernel 6.6.87.2-microsoft-standard-WSL2, 16 CPU, 22 435 520 512 B RAM |
| Docker Server / Compose | 29.8.2 / 5.6.0 |
| Python | 3.11.15 (jsonschema 4.26.0; pytest 9.2.0 через uv) |
| .NET SDK хоста / сборочный образ | 11.0.100 / `mcr.microsoft.com/dotnet/sdk:10.0` `sha256:fe0fd4e93bd2fbb47c883b7a6369e5c8d3db8bf01cdc5981f6ee35fbdf3ff4fb` |
| Runtime продукта в контейнерах | Microsoft.NETCore.App 10.0.15 |
| PostgreSQL образ | `postgres:18.6-alpine3.24` `sha256:9ba53c7d41ea093baf5c1ba635ba5434c4f979880527d49bb7d9237d3193085b` (идентичен во всех трёх замерах и в ноябрьском 1M) |
| План питания | Сбалансированная `381b4222-f694-41f0-9685-ff5bb260df2e`; сон от сети отключён (STANDBYIDLE AC=0), во время прогонов не менялся |
| Диск C: свободно | ~290 GB |
| Фоновая нагрузка | контейнеры пользователя searxng, omniroute, dockhand (работали во всех прогонах); прогоны последовательные, без параллельной нагрузки |

Образы api/worker/http собираются драйвером заново для каждого сеанса из Dockerfile
продукта; ID различаются между сеансами, но исходники идентичны: `source_sha256` обоих
HEAD-замеров `62499c7f3af1b636ecdcddfe7f4b14e089fc2bbfdd7054a757f4d21adf114c26`,
baseline `fb2e773416a8c3f274ab0f829c078d9dc8d68d6cf42b028d3c65d3cd126f6972`.
Полные ID образов каждого сеанса — в `manifest.json`/`inventory.json` и
`artifacts/performance/epic84-50k/<label>/verification.json`.

## 4. Проба расширения (E08-REQ-25)

Образцы: `samples/probe-channel/` (в csproj не входят, продукт не меняется).
Состав и инструкция подключения — [samples/probe-channel/README.md](../../../samples/probe-channel/README.md).

Канал образцов называется **`probe-demo`** — уникальное имя: тестовый хук
`ChannelRegistry.Register` в существующих тестах регистрирует канал `probe`, и совпадение
имён дало бы дубль при сканировании Core (коллизия `Register`).

Проба выполнена на свежем worktree HEAD `fe7b5554`: образцы скопированы в `src`/`tests`,
сборка Release в Docker `sdk:10.0`, тесты против отдельного PostgreSQL (migrator применён).

```powershell
# раннер пробы (сырой артефакт вне Git): artifacts/probe-channel/run-probe.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File artifacts/probe-channel/run-probe.ps1 -Worktree <worktree>
# полный набор на пробной копии: тот же раннер с -FullSuite (добавляет migrator и снимает фильтр)
# внутри контейнера sdk:10.0:
dotnet build src/PackCall.Migrator -c Release
dotnet build tests/PackCall.Test -c Release
dotnet run --project src/PackCall.Migrator -c Release --no-build
dotnet test tests/PackCall.Test -c Release --no-build --filter FullyQualifiedName~ProbeChannelPostgresTests
```

Результат: **сборка 0 ошибок/предупреждений; проба 5/5 Passed, 0 пропусков**
(`artifacts/probe-channel/708f9310-5d83-4c92-a7d6-dd60e1253bd9/full.trx`, `probe-result.json`):

| Тест | Что подтверждает |
| --- | --- |
| `ProbeChannelAndBothOperators_AreDiscoveredAfterBuild` | канал `probe-demo` и оба оператора обнаружены после сборки; `GET /api/channels` содержит probe-demo; нормализация и валидация адреса |
| `TwoCampaigns_ExplicitOperators_EachConfirmsItsDeliveries` | контакт→две кампании с явным `operators`→Sent каждым модулем; закреплённые маршруты не подменяются; журнал: одна терминальная запись на доставку; контакт без probe-demo-адреса не даёт доставок |
| `SnapshotSurvivesAddressPatch_NoExtraOrRepeatCalls` | SM-2-эквивалент: снимок неизменен после PATCH, вызовов ровно по числу доставок, без повторов/лишних |
| `WorkerStopAndExpiredLease_RecoverWithoutFalseTerminal` | SM-6-эквивалент: остановка Worker не создаёт ложных Sent/Failed; после истечения закрепления доставка возвращена и кампания завершена без ручной правки БД |
| `LateResultAfterRecapture_IsNotApplied` | SM-6-эквивалент: устаревший результат не применяется (StaleResult), строка и журнал неизменны |

Diff свежей копии — **только 5 новых файлов** (`artifacts/probe-channel/probe-diff-stat.txt`):

```text
src/PackCall.Core/Channels/ProbeChannel.cs                  |  19 +
src/PackCall.Infrastructure/Sending/Modules/ProbeAlphaModule.cs | 23 +
src/PackCall.Infrastructure/Sending/Modules/ProbeBetaModule.cs  | 23 +
src/PackCall.Infrastructure/Sending/ProbeSender.cs          |  12 +
tests/PackCall.Test/Integration/Probe/ProbeChannelPostgresTests.cs | 482 +
5 files changed, 559 insertions(+)
```

Существующие классы регистрации, точки входа Api/Worker и API не правились. Контракт
продукта сохранён: `mixed.py` на HEAD без образцов проверяет
`GET /api/channels == ["email","telegram"]` — PASS (раздел 6).

**Раскрытая стоимость расширения (E08-REQ-28).** Добавление канала в Core меняет
`ChannelRegistry.Names`, поэтому точные контрактные проверки списка каналов требуют
обновления ожидаемых списков — это стоимость расширения, а не правка продуктовых классов.
На пробной копии без обновления этих проверок падают ровно три теста:
`ChannelRegistryTests.DiscoversCoreStrategiesAndResolvesExactNames`,
`ChannelRegistryTests.RegisterRejectsExistingNameWithoutChangingRegistry`,
`ChannelsApiPostgresTests.ListsSupportedChannelsInBothSenderModes` (ожидают
`["email","telegram"]`). Коллизия `ChannelRegistry.Register` при уникальном имени устранена:
тесты с хуком (`RegisterAddsProbeAndDisposeRemovesIt`,
`StaleRegistrationDoesNotRemoveReRegisteredChannel`, `WorkerRoutePostgresTests`,
`ChannelRegistryApiPostgresTests`) проходят. Полный набор на пробной копии (migrator
применён) зафиксирован честно: **494 теста, 491 Passed, 3 Failed, 0 пропусков** — падают
только три раскрытые проверки списка выше; проба 5/5; тесты с хуком Register,
`WorkerRoutePostgresTests`, `ChannelRegistryApiPostgresTests`, `MigrationAppliedTests` —
15/15 Passed (коллизия Register устранена). Evidence:
`artifacts/probe-channel/708f9310-5d83-4c92-a7d6-dd60e1253bd9/full.trx`. Первый прогон
раннера без migrator дал дополнительный сбой `MigrationAppliedTests` (артефакт раннера,
устранён добавлением migrator; `artifacts/probe-channel/48fb1365-7858-4d0f-86f0-4a50485660c9/full.trx`).

## 5. Замер 50 000 доставок (E08-REQ-27, comparative)

**Команда (одинакова для всех прогонов, драйвер своего checkout):**

```powershell
python scripts/performance/run.py --profile small-http --count 50000 --workers 2
```

HEAD-замеры из корня репозитория (`86c58a1`), baseline — из чистого worktree
`fa4ff8e` (его собственный драйвер). Раннер с построчной сверкой:
`artifacts/epic84-50k/run_50k.py --product-root <checkout> --label <label>`.

**Фиксированные параметры** (`effective_settings`, идентичны во всех прогонах):
Parallelism=4, BatchSize=10, lease 90 s, recovery 15 s, idle 0,25 s, error delay 5 s,
HTTP timeout 5 s, `simulate_errors=false`, `operator_mode=http`, `environment=test`,
2 Worker, тестовый HTTP-оператор `PackCall.TestEmailOperator` в Docker. Подготовка
(seed 50 000 контактов + формирование кампании через API) — вне окна.

**Окно и формулы.** Основное окно — lifecycle драйвера `processing`→`draining`
(монотонные часы; `protocol=None`, completion.json не пишется). Кросс-чек по часам БД:
`campaigns.started_at` → `max(occurred_at)` журнала Sent. Throughput = 50 000 / окно.
Разброс = `100 × (max − min) / median` (формула `baseline.py:74`). Погрешность:
опрос раз в 1 с + время snapshot (≤~1–2 с на окно ~50–60 с); offset часов PostgreSQL
относительно драйвера ~+36 мс (clock-initial.json, неопределённость ~40 мс).

| Прогон | Сеанс | Окно драйвера, с | Окно БД, с | Throughput драйвер, дост./с | Throughput БД, дост./с | Уникальных Sent (БД) | Failed | Повторных захватов |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| HEAD run1 | `251228fa-7b0b-46ef-8943-dd5b79ab110a` | 59,469 | 58,878 | 840,77 | 849,22 | 50 000 | 0 | 0 |
| HEAD run2 | `f18220de-d933-4b54-9624-078de96f9c54` | 59,422 | 58,956 | 841,44 | 848,10 | 50 000 | 0 | 0 |
| Baseline fa4ff8e | `d9c6f12d-9779-43d5-a112-342141487d53` | 49,703 | 49,374 | 1005,98 | 1012,68 | 50 000 | 0 | 0 |

- **Сверка отчёт==БД:** `count(DISTINCT delivery_id)` по журналу `new_status=2` = 50 000
  в каждом прогоне; `final.json sent=50 000, failed=0`; `capture_entries=terminal_entries=50 000`,
  `release_entries=0`; `observed_repeat_captures=0` (нижняя оценка, журнал неатомарен).
  Окно ≤60 мин выполнено с большим запасом.
- **Вклад обоих Worker** (кумулятивные счётчики `terminal.sent` процессов):
  HEAD run1 25 000+25 000; HEAD run2 25 000+25 000; baseline 24 950+25 050.
- **Разброс HEAD:** 0,079% (драйвер) / 0,132% (БД) ≤5% — серия стабильна, повтор не требуется.
- **Сравнение с baseline:** медиана HEAD 841,11 дост./с (драйвер) / 848,66 (БД);
  baseline 1005,98 / 1012,68. Итоговая версия **медленнее baseline на ~16,4% (драйвер) /
  ~16,2% (БД)**; отношение baseline/HEAD ≈ 1,196 / 1,193.
- **Backfill старта в окне:** старт кампании HEAD обновляет 50 000 доставок с
  NULL-operator в транзакции start (денормализация 8.5): вызов start 0,938/0,906 с
  против 0,063 с у baseline (разница ~0,85 с входит в окно). Остальная разница окон
  (~8,9 с) — путь захвата/обработки as-is. Тюнинг worker-пути/схемы/индексов ради замера
  не выполнялся (запрет плана); сравнение join vs денормализация — по факту этого замера.
- Артефакты сеансов (manifest, profile, lifecycle, processing-epoch, initial/final,
  final-journal, repeat-captures, samples, processes, inventory, clock) сохранены в
  `artifacts/performance/epic84-50k/<label>/<session>/`; сверка —
  `artifacts/performance/epic84-50k/<label>/verification.json`. Docker-ресурсы сеансов
  удалены `cleanup.py` после сверки (exit 0). `delivery-checkpoints.json` драйвер пишет
  только для профиля 1m; для 50k окно считается по lifecycle + сверка SQL (раздел 8).
- **Это comparative-замер 50k, не 1M-сертификация.** Экстраполяция на 1M не выполнялась;
  MEAS-5 остаётся открытым до отдельного 1M-сеанса (решение владельца 20.12.2026).

## 6. SM-2 / SM-6 / Telegram mixed на итоговом HEAD (E08-REQ-26)

| Проверка | Команда | Результат | Артефакты |
| --- | --- | --- | --- |
| Полный .NET-прогон (SM-2 в составе) | `python scripts/performance/postgres_tests.py` | exit 0; **489/489 Passed, 0 пропусков**; `CampaignAudiencePostgresTests.WorkerSendsOnlySelectedPairsUsingDraftAddresses` в TRX | `artifacts/performance/fa8b8427-e73b-4d73-a11a-bee67babbee8/full.trx` |
| SM-6 A (5 сценариев отказа) | `python tests/acceptance/workers/sm6/run.py` | PASS timeout/exception/cancellation/mismatch/rejection; false_sent=0, false_failed=0; неизвестные исходы восстановлены до Sent, подтверждённый отказ → Failed; кампании Completed | `artifacts/acceptance/sm6-a/317350c06dc1/results.json` |
| SM-6 B/C (SIGKILL Worker, устаревший результат) | `python tests/acceptance/workers/sm6/run_bc.py` | PASS B (exit 137, до истечения 0 возвратов, восстановление Waiting→повторный захват) и C (StaleResult, 0 затронутых строк, строка/журнал неизменны, 1 терминальная запись, Completed); false_sent=0, false_failed=0 | `artifacts/acceptance/sm6-bc/84198dcbe071/results.json` |
| Telegram mixed | `python -B tests/acceptance/telegram/mixed.py packcall-epic84-tg-ed58bd4b` (стенд по README, `DOCKER_REGISTRY=packcall-telegram-local/`, `TELEGRAM_MOCK_PROFILE=free`) | PASS mixed_success / mixed_429_retry_after / mixed_429_no_retry_after / mixed_lost_reply / mixed_timeout; эмулятор probe.py и 4 unittest OK; `GET /api/channels == ["email","telegram"]` | `artifacts/epic84-50k/logs/telegram-*.log` |

SM-6 A и полный .NET-прогон выполнены на SHA `6822830`, SM-6 B/C и Telegram mixed — на
`86c58a1` (продукт идентичен, чистое дерево); Docker 29.8.2, Compose 5.6.0,
PostgreSQL 18.6, runtime 10.0.15.

## 7. Стоимость (E08-REQ-28)

Методика: `git diff --numstat` + пофайловый diff; **чистые строки** — без пустых и без
комментариев (C#: `//`, `///`, `/*`, `*`, `*/`; Python/sh/ps1/yml: `#`; SQL: `--`);
код с хвостовым комментарием считается кодом (консервативно). Миграции исключаются из
чистых строк продукта; служебные (docs/scripts/samples/_bmad/корневые) — отдельно.
Скрипт подсчёта: `artifacts/epic84-50k/count_cost.py`; сводка по файлам:
[cost-summary.json](cost-summary.json). Диапазон рефакторинга: `fa4ff8e..6822830`
(итоговый код продукта и тесты; evidence-документы story 8.6 в стоимость не входят).

### Рефакторинг эпика (fa4ff8e..6822830, без samples)

| Категория | Файлов | +строк | −строк | Чистые + | Чистые − |
| --- | --- | --- | --- | --- | --- |
| Продукт src/ (без миграций) | 40 | 842 | 147 | **692** | **145** |
| Миграции (исключены из чистых) | 7 | 1355 | 1 | — | — |
| Тесты | 45 | 3019 | 216 | 2678 | 214 |
| docs (включая openapi.v1.json +760/−105) | 6 | 954 | 111 | 928 | 111 |
| scripts | 1 | 2 | 1 | 2 | 1 |
| Корневые служебные (README, compose) | 6 | 65 | 23 | 57 | 23 |
| **Итого рефакторинг** | **105** | **6237** | **499** | | |

Полный diff со samples: 112 файлов +6887/−499; src/ всего 47 файлов +2197/−148
(совпадает с Code Map плана).

### Подключение пробного канала (проба, только новые файлы)

| Категория | Файлов | +строк | Чистые + |
| --- | --- | --- | --- |
| Продукт (канал + 2 модуля + отправитель) | 4 | 77 | **56** |
| Тесты пробы (SM-2/SM-6 эквиваленты + путь) | 1 | 482 | **433** |
| **Итого код пробы** | **5** | **559** | **489** |
| Инструкция и параметры (README, config; служебные) | 2 | 114 | 91 |

Стоимость рефакторинга и пробы разделена: рефакторинг — изменение существующего продукта
(105 файлов), проба — только добавление 5 новых файлов без правок существующих классов.
Дополнительная раскрытая стоимость расширения — обновление ожидаемых списков в трёх
точных контрактных проверках (2 файла тестов, §4); в diff пробы не входит, продуктовые
классы не меняются. Машиночитаемая сводка [cost-summary.json](cost-summary.json) повторяет
разделение: рефакторинг без samples (105/+6237/−499), миграции отдельным списком
(исключены из чистых строк продукта), проба и служебные образцы — отдельные бакеты.

## 8. Инструкция повторения замера

Нужны Windows, Git, Python 3.11+ (jsonschema), Docker Desktop с Linux-контейнерами,
свободное место ≥4 GiB; сон Windows отключить, фоновую нагрузку зафиксировать.

```powershell
# 1. HEAD: из корня репозитория на чистом дереве целевого коммита
python scripts/performance/run.py --profile small-http --count 50000 --workers 2
# драйвер напечатает путь сеанса artifacts/performance/<session>

# 2. Baseline: чистый checkout fa4ff8e, его собственный драйвер
$base = Join-Path $env:TEMP ("packcall-baseline-" + [guid]::NewGuid().ToString('N'))
git worktree add --detach $base fa4ff8eb91a99d35973c3360570a8fa45ca8cb1e
Push-Location $base
python scripts/performance/run.py --profile small-http --count 50000 --workers 2
Pop-Location

# 3. Сверка уникальных Sent и окна по часам БД (том сеанса ещё существует)
#    volume = <project>_data из session.json сеанса
docker run -d --name verify -v <project>_data:/var/lib/postgresql postgres:18.6-alpine3.24
docker exec -i verify psql -U postgres -d performance -qAt -v ON_ERROR_STOP=1 -c @"
SELECT json_build_object(
  'unique_sent', (SELECT count(DISTINCT delivery_id) FROM delivery_status_journal WHERE new_status = 2),
  'last_sent_utc', (SELECT max(occurred_at) FROM delivery_status_journal WHERE new_status = 2),
  'started_at', (SELECT started_at FROM campaigns),
  'sent', (SELECT count(*) FROM deliveries WHERE delivery_status = 2),
  'failed', (SELECT count(*) FROM deliveries WHERE delivery_status = -1));
"@
docker rm -f verify
# окно драйвера: lifecycle.jsonl event=draining.elapsed_start_s − event=processing.elapsed_start_s
# разброс: 100 × (max − min) / median по throughput двух HEAD-прогонов; >5% → повтор серии

# 4. Офлайн-анализ и очистка Docker-ресурсов (артефакты сохраняются)
python scripts/performance/analyze.py --session <session>
python scripts/performance/cleanup.py --session <session>
```

Готовый раннер с автоматической сверкой и очисткой: `artifacts/epic84-50k/run_50k.py`
(сырой артефакт вне Git; ключевые формулы и SQL приведены выше).

## 9. Инструкция расширения (русский)

Полная инструкция: [samples/probe-channel/README.md](../../../samples/probe-channel/README.md).
Кратко:

1. Скопировать файлы образцов в свежую копию: `ProbeChannel.cs` →
   `src/PackCall.Core/Channels/`; `ProbeSender.cs` → `src/PackCall.Infrastructure/Sending/`;
   `ProbeAlphaModule.cs`/`ProbeBetaModule.cs` → `src/PackCall.Infrastructure/Sending/Modules/`;
   тест → `tests/PackCall.Test/Integration/Probe/`.
2. Включить модули: `Operators__ProbeAlpha__Enabled=true`,
   `Operators__ProbeBeta__Enabled=true` (API и Worker) либо фрагмент
   `config/probe-operators.json`; окружение `PACKCALL_ENVIRONMENT=test`.
3. Пересобрать продукт (обнаружение каналов/модулей — сканирование сборок при старте).
4. Канал `probe-demo` и операторы доступны без правок существующих классов регистрации,
   API и точек входа; при двух включённых операторах кампании передают
   `operators=[{channel:"probe-demo",name:…}]` явно. Имя канала должно быть уникальным
   (не `probe` — его регистрирует тестовый хук).
5. Обновить точные контрактные проверки списка каналов (`ChannelRegistryTests`,
   `ChannelsApiPostgresTests`) — раскрытая стоимость расширения (§4); продуктовые
   классы не меняются.
6. Проверка: `dotnet test tests/PackCall.Test --filter FullyQualifiedName~ProbeChannelPostgresTests`
   (нужен PostgreSQL, `PACKCALL_TEST_POSTGRES`).

## 10. Локальные проверки

| Команда | Результат |
| --- | --- |
| `python scripts/performance/postgres_tests.py` | exit 0; 489/489, TRX без пропусков |
| `python scripts/ci/check_utf8_sources.py` | OK: 180 файлов strict UTF-8, без U+FFFD |
| `python tests/acceptance/workers/sm6/run.py` | PASS A (5 сценариев) |
| `python tests/acceptance/workers/sm6/run_bc.py` | PASS B/C |
| `python -B tests/acceptance/telegram/mixed.py <project>` | PASS 5 сценариев |
| `python -m unittest discover -s tests/tools/ci -p "test_*.py" -q` | OK: 21 тест |
| `uv run --python 3.11 --with pytest==9.2.0 --with jsonschema==4.26.0 python -m pytest tests/tools/performance -q` | 77 passed + 79 subtests, 0 skipped (`check_junit.py --forbid-skipped` OK) |
| Проба: сборка + тесты (раздел 4) | 0 ошибок/предупреждений; проба 5/5; полный набор на пробной копии 491/494 Passed, 3 Failed — раскрытые проверки списка (§4) |
| `run.py --profile small-http --count 50000 --workers 2` ×3 | completed; 50 000 уникальных Sent == БД; разброс 0,079% |

## 11. Риски и ограничения

- **Не 1M-сертификация:** объём сокращён владельцем; MEAS-5/#27 открыты. Поведение на
  1M (контеншн, backfill 1M строк в окне) этим замером не подтверждено.
- **Регрессия ~16% к baseline на 50k as-is:** вклад денормализации/backfill (~0,85 с в
  окне) и пути захвата/обработки. Тюнинг запрещён планом до отдельного решения; при
  подготовке 1M-сертификации владельцу следует решить, оптимизировать ли путь захвата.
- Квантование окна опросом (~1–2 с при окне ~50–60 с) одинаково для всех прогонов;
  разброс серии 0,08–0,13% существенно ниже порога 5%.
- `observed_repeat_captures` — нижняя оценка (журнал неатомарен).
- Подключение канала к продукту требует обновления точных контрактных проверок списка
  каналов (3 теста, §4) — раскрытая стоимость расширения; коллизия имён с тестовым хуком
  `probe` устранена уникальным именем `probe-demo`.
- Сырые артефакты хранятся локально вне Git (`artifacts/`); доказательность обеспечивают
  сводки, команды и SHA в этом отчёте (политика EVIDENCE.md).
