# Эпик 98 — гарантии доставки, замер 50 000 HTTP-доставок и стоимость архитектуры

- **Дата:** 2026-12-22
- **Трассировка:** E09-REQ-41, E09-REQ-42, E09-REQ-43; INV-1…INV-5
- **План:** `_bmad-output/initiative-packcall/tickets/epic-independent-operators/tickets/story-operator-acceptance.md`
- **Сырые артефакты:** вне Git, в `artifacts/`; в Git — эта сводка, [cost-summary.json](cost-summary.json) и команды воспроизведения.

## 1. SHA и состояние продукта

| Роль | Полный SHA |
| --- | --- |
| Baseline до эпика 98 | `b1e5ce648da167ddacae8154f942d6bbfd0267a7` |
| Временный коммит пробы 9.16 | `a747c795107ec9398965c6e423e273d3e5fb6fd2` |
| Итоговая версия продукта для проверок и замеров | `bd62e25387c90ec386f180a4f21b289408eaafbc` |

`bd62e25387c90ec386f180a4f21b289408eaafbc` удаляет пробные реализации `probe-demo` из
продукта и тестов и возвращает строгие ожидания `["email","telegram"]`; дерево этого коммита
совпадает с `0163630f0f60ca0e23b073753c47ce72ffade83e` (`git diff --quiet 0163630f bd62e253`
завершился с кодом 0). Образец остаётся только в `samples/probe-channel/` и не входит ни в один
csproj. В итоговых `src/` и `tests/` нет канала или модулей пробы; тестовые двойники
`ProbeChannel`/`ProbeKey` в существующих тестах — это тестовые хуки, а не пробный канал.
`mixed.py` на итоговой версии проверяет `GET /api/channels == ["email","telegram"]`.

## 2. Среда

| Параметр | Значение |
| --- | --- |
| Хост | Windows 11 Pro 10.0.28000, AMD Ryzen 7 7700 8-Core, 33 346 736 128 B RAM |
| Docker | Engine 29.8.2, Compose v5.6.0, WSL2 Linux containers; VM 16 CPU, 22 435 524 608 B RAM |
| Python и зависимости | Python 3.11.15, jsonschema 4.26.0; pytest 9.2.0 через `uv` |
| .NET | SDK 11.0.100 на хосте; сборка и тесты — `mcr.microsoft.com/dotnet/sdk:10.0`; runtime продуктовых образов 10.0.15 |
| PostgreSQL | образ `postgres:18.6-alpine3.24`, digest `sha256:9ba53c7d41ea093baf5c1ba635ba5434c4f979880527d49bb7d9237d3193085b` в обоих замерах |
| Отправка | только тестовые Email/Telegram-эмуляторы и in-process отправители; реальные получатели и секреты не использовались |

Оба замера `small-http` выполнены на чистом дереве (`manifest.dirty=false`) в отдельных
checkout-ах соответствующих SHA. Продуктовые образы собраны из Dockerfile каждого снимка;
их ID различаются, как и `source_sha256`, потому что менялись код продукта и путь эмулятора.
`effective_settings` и `settings_sha256`
(`ca4475e3baef18fb68473c67e011ee5a3194a5d0e14834008b7aad94ae7c6f6c`) совпали.

## 3. Локальные проверки, SM-2, SM-6 и смешанная кампания

Все проверки выполнены на итоговой версии `bd62e25387c90ec386f180a4f21b289408eaafbc`;

| Проверка | Команда | Результат | Артефакт |
| --- | --- | --- | --- |
| Сборка | `dotnet build PackCall.slnx -c Release` | 0 ошибок, 0 предупреждений | `artifacts/epic98-build.log` |
| UTF-8 | `python scripts/ci/check_utf8_sources.py` | OK: 209 файлов strict UTF-8, без U+FFFD | вывод команды |
| CI tools | `python -m unittest discover -s tests/tools/ci -p "test_*.py" -v` | 21 тест, OK | вывод команды |
| Operators tools | `python -m unittest discover -s tests/tools/operators -p "test_*.py" -v` | 14 тестов, OK | вывод команды |
| Offline performance | `uv run --python 3.11 --with pytest==9.2.0 --with jsonschema==4.26.0 python -m pytest tests/tools/performance -q --junitxml=artifacts/python-offline-epic98.xml` | 79 passed, 79 subtests; проверка JUnit: 158 тестов, 0 skipped | `artifacts/python-offline-epic98.xml` |
| Полный .NET на PostgreSQL | `python scripts/performance/postgres_tests.py` | 809/809 Passed, 0 Failed, 0 Skipped; `ProbeChannelPostgresTests` в TRX: 0 | `artifacts/performance/0343bc8b-dcea-4477-b601-7b0949c1752d/full.trx` |
| SM-2 | `dotnet test ...` в составе `postgres_tests.py` | `CampaignAudiencePostgresTests.WorkerSendsOnlySelectedPairsUsingDraftAddresses` — Passed; `StartRejectsMissingOperatorBeforeWorkerCanCapture` (mixed=False/True) — Passed | тот же TRX |
| SM-6 A | `python tests/acceptance/workers/sm6/run.py` | PASS timeout, exception, cancellation, mismatch, rejection; `false_sent=0`, `false_failed=0`; кампании Completed | `artifacts/acceptance/sm6-a/b8ee3fd21040/results.json` |
| SM-6 B/C | `python tests/acceptance/workers/sm6/run_bc.py` | PASS B (SIGKILL exit 137, recovery Waiting→повторный захват) и C (`StaleResult`, 0 затронутых строк, строка/журнал неизменны, 1 терминальная запись, Completed); `false_sent=0`, `false_failed=0` | `artifacts/acceptance/sm6-bc/f59d84d55a92/results.json` |
| Mixed Telegram | Compose test-профиль + `probe.py`, `unittest discover -s tests/acceptance/telegram`, `python -B tests/acceptance/telegram/mixed.py <project>` | probe PASS; 4 unittest OK; mixed PASS: success, 429 retry_after, 429 no_retry_after, lost_reply, timeout; стенд остановлен и том удалён | `artifacts/epic98/mixed.log` |
| Сборки образов | `docker build` для API, Worker, Migrator и `tests/Emulators/Email` | все четыре образа собраны | `artifacts/epic98/docker-*.log` |
| Публикация Migrator | `dotnet publish src/PackCall.Migrator -c Release -o artifacts/epic98/migrator-publish` | в публикации только `PackCall.Core.dll`, `PackCall.Infrastructure.dll`, `PackCall.Migrator.dll`; `PackCall.Operators.dll` отсутствует | `artifacts/epic98/migrator-publish/` |

SM-6 A и B/C выполнены из чистого checkout-а итогового SHA; mixed и SM-6 не запускались на
грязном рабочем дереве (SM-6 намеренно требует чистый checkout). Число тестов полного набора
уменьшилось с 814 до 809 ровно на пять тестов пробы 9.16; скрытых пропусков нет.
Команды SM-6 и mixed применимы к `bd62e25387c90ec386f180a4f21b289408eaafbc`; сырые артефакты
сохранены рядом с рабочим деревом.

## 4. Замер 50 000 HTTP-доставок

Команда для каждого снимка (каждый использует собственный `scripts/performance`):

```powershell
python scripts/performance/run.py --profile small-http --count 50000 --workers 2
```

Профиль без имитации отказов: `Parallelism=4`, `BatchSize=10`, lease 90 s, recovery 15 s,
idle 0.25 s, error delay 5 s, HTTP timeout 5 s, `simulate_errors=false`, `operator_mode=http`,
окружение `test`, два Worker, синтетический EmailMockAgnosticHttp. Подготовка 50 000 контактов
и формирование кампании не входят в окно.

| Версия | Сессия | Окно драйвера, с | Скорость драйвера, дост./с | Окно БД, с | Скорость БД, дост./с | Уникальных `Sent` в БД | `Sent` строк журнала | `Failed` | Вклад Worker |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| Baseline `b1e5ce6` | `bdc3196b-099e-4428-a108-0da0ccd3904b` | 50,938 | 981,59 | 49,354 | 1 013,09 | 50 000 | 50 000 | 0 | 25 000 + 25 000 |
| Итоговая `bd62e25` | `93649c42-5020-4ead-ae3d-d95f2a4e4742` | 48,046 | 1 040,67 | 47,625 | 1 049,86 | 50 000 | 50 000 | 0 | 24 970 + 25 030 |
| Разность (итог − baseline) | | −2,892 | +59,08 (+6,02%) | −1,729 | +36,78 (+3,63%) | 0 | 0 | 0 | |

Окно драйвера — монотонные метки `processing`→`draining` из `lifecycle.jsonl`. Кросс-чек
по часам БД — `campaigns.started_at`→`max(occurred_at)` журнала `Sent`; разница окон связана
с часами процессов и дискретностью опроса. Скорость = 50 000 / длительность окна.

Сверка с PostgreSQL выполнена по сохранившемуся тому каждого сеанса:

- `count(DISTINCT delivery_id)` журнала `new_status=2` = **50 000** в обоих сеансах;
  `final.json` = 50 000 `Sent` / 0 `Failed`; `deliveries` всего 50 000; кампания в
  статусе `Completed` (2). `analyze.py`: `observed_terminal = {sent: 50000, failed: 0}`,
  `db_terminal_delta = 50000`, `reconciliation_difference = 0`, `quality = ["partial"]`.
- `repeat-captures.json`: 0 наблюдаемых повторных захватов в каждом сеансе (нижняя оценка:
  журнал захватов неатомарен).
- Оба запуска завершились `workload_status=completed`, `telemetry_status=complete`,
  `run_exit_code=0`, `cleanup_exit_code=0`. Docker-ресурсы сеансов удалены; сырые артефакты
  остались в `artifacts/performance/epic98-50k/`.

Это сравнительный замер **50 000** доставок, по одному запуску на версию. Он показывает
наблюдаемую разность в одинаковых параметрах и не доказывает устойчивое ускорение или
замедление; вывод о стабильности требует серии. Экстраполяции на 1 млн доставок/ч нет,
полная сертификация 1M относится к #27. Драйверы baseline и итоговой версии отличаются только
путём к эмулятору Email и составом `source_sha256`; одинаковые `effective_settings` и
`settings_sha256` подтверждают сопоставимость профиля.

## 5. Стоимость архитектуры

Методика: `git diff -M` baseline `b1e5ce648da167ddacae8154f942d6bbfd0267a7` → итоговый
продукт `bd62e25387c90ec386f180a4f21b289408eaafbc`. Чистые строки — добавленные/удалённые
строки diff без пустых строк и комментариев (`//`, `///`, `/*`, `*`, `*/`, `#`, `--`; строка
с кодом и хвостовым комментарием считается кодом). Сгенерированные миграции и служебные
записи проектов (`.csproj`, `.slnx`, `.dcproj`) исключены из чистых строк. В диапазоне нет
изменённых миграций; семь служебных файлов проектов дают +45/−4 сырых строки и в чистые
строки кода не входят. Пофайловая сводка — [cost-summary.json](cost-summary.json).

### Чистые строки `src` и `tests` по языкам

| Область | Язык | Файлов | Чистые + | Чистые − | Δ |
| --- | --- | ---: | ---: | ---: | ---: |
| `src` | C# | 71 | 1 194 | 514 | +680 |
| `src` | Python | 0 | 0 | 0 | 0 |
| **`src`, итого** | | **71** | **1 194** | **514** | **+680** |
| `tests` | C# | 46 | 6 519 | 379 | +6 140 |
| `tests` | Python | 16 | 1 146 | 190 | +956 |
| **`tests`, итого** | | **62** | **7 665** | **569** | **+7 096** |
| **`src` + `tests`, итого** | **C# + Python** | **133** | **8 859** | **1 083** | **+7 776** |

Пять файлов эмуляторов перенесены из `src/PackCall.TestEmailOperator` и
`tests/acceptance/telegram` в `tests/Emulators` без изменения содержимого (Git `R100`);
их чистый вклад — **0 добавленных и 0 удалённых строк**. Перенос не сокращает общий объём
кода; сокращение даёт только удаление/изменение строк, а не путь файла.

### Изменения по категориям (сырые строки Git)

| Категория | Файлов | + | − | Примечание |
| --- | ---: | ---: | ---: | --- |
| Продуктовый `src`, C# | 71 | 1 377 | 600 | 47 существующих (29 M, 9 R, 9 D) и 24 новых; чистые +1 194/−514 |
| Миграции | 0 | 0 | 0 | сгенерированных миграций в diff нет |
| Служебные файлы проектов | 7 | 45 | 4 | исключены из чистых строк (чистые 0/0) |
| `.NET` тесты `tests/PackCall.Test` | 44 | 7 142 | 387 | C# 43 файла + csproj; чистые C# +6 494/−370 |
| C# test-harness `Worker.Probe`/`Workers.Acceptance` | 3 | 25 | 9 | чистые +25/−9 |
| Python-инструменты `tests/tools` | 3 | 409 | 16 | чистые +386/−16 |
| Python/стенд `tests/acceptance` | 17 | 858 | 217 | 11 Python-файлов +760/−174 чистыми; остальное YAML/README/env |
| Эмуляторы `tests/Emulators` | 5 | 0 | 0 | чистые переносы R100, Δ 0 |
| Документация (`docs/`, README, README тестов) | 9 | 222 | 70 | 8 Markdown + `openapi.v1.json`; чистые +214/−70 |
| Стенд и запуск (compose, Dockerfile, scripts/performance, tests/acceptance, tests/Emulators) | 34 | 925 | 251 | в том числе 5 чистых переносов; Python стенда +776/−180 |
| Образцы `samples/probe-channel` | 8 | 68 | 57 | C# 7 + JSON 1; чистые +56/−45 |
| **Весь diff** | **175** | **10 184** | **1 373** | чистые всего +9 181/−1 235 (включая docs, samples и конфиг) |

Категории «документация» и «стенд» пересекаются по смыслу для README внутри
`tests/acceptance`; в первичных bucket-ах файл считается один раз. Первичные bucket-и
`samples`, `docs`, `scripts`, `stand`, `tests_*` в [cost-summary.json](cost-summary.json)
содержат пофайловый разбор.

### Существующие файлы приложения, контракты, тесты, документация, стенд

- **Существующие файлы приложения:** 47 файлов `src/` (29 изменено на месте, 9 перенесено с
  правками, 9 удалено из старых мест), чистые **+343/−514**. **Новые файлы приложения:** 24,
  чистые **+851/−0**. Итого продуктовый `src`: 71 файл, чистые +1 194/−514.
- **Контракты:** слой `PackCall.Core` — 24 файла (14 изменено, 9 новых, 1 перенос `OperatorKey`)
  с чистыми +138/−40; контракт API — `docs/api/README.md` и `docs/api/openapi.v1.json`, 2 файла
  с чистыми +23/−11. Итого 26 продуктовых файлов контрактного слоя, чистые +161/−51 (sample
  `ProbeChannel.cs` в это число не входит). Новые/перенесённые контракты Core: `OperatorKey`,
  `ISendQuotaStore`, `IOperatorReadiness`, `SendException`, `OperatorMeasurementProfile`,
  `PackCallConfigurationException`, `PackCallEnvironment`, `SendQuotaStoreException`,
  `CampaignMessageValidationException`. Контракты Operators: `IOperatorModule`,
  `IWorkerOperatorInitializer`. `ChannelStorageText` — внутренний helper Core, не контракт.
- **Тесты:** 133 файла исходного кода `src`+`tests` дают чистые +8 859/−1 083; отдельно
  .NET-тесты 47 файлов (включая 3 harness) и Python-файлы в `tests` 16 файлов
  (11 acceptance + 3 tools + 2 перенесённых файла эмулятора; вклад переносов 0),
  чистые +1 146/−190.
- **Документация:** 9 файлов, +222/−70 сырых строк (README, ADR 0008/0009, API/архитектурный
  README, OpenAPI, README тестов и образца).
- **Стенд:** 34 файла стенда и запуска, +925/−251 сырых строк; перенос эмулятора — 5
  файлов R100 и 0 чистых строк.

### Diff пробы 9.16 отдельно

Временный коммит пробы `a747c795107ec9398965c6e423e273d3e5fb6fd2` относительно `0163630`:
7 файлов, сырые **+571/−3**, чистые **+501/−3**.

| Часть пробы | Файлов | Сырые +/− | Чистые +/− |
| --- | ---: | ---: | ---: |
| Продукт: `ProbeChannel`, `ProbeSender`, два модуля | 4 | +83/−0 | +62/−0 |
| .NET-тесты: новый тест пробы и два файла точных ожиданий каналов | 3 | +488/−3 | +439/−3 |
| **Итого проба** | **7** | **+571/−3** | **+501/−3** |

Существующих классов приложения проба не меняла; два изменённых существующих файла — это
точные проверки списка каналов в тестах. После `bd62e25` файлы пробы удалены, ожидания
возвращены; вклад пробы в итоговый объём продукта равен **нулю**.

## 6. Граф проектов и потребители контрактов

Прямые проектные ссылки итоговой версии:

```text
PackCall.Core          —
PackCall.Operators     → PackCall.Core
PackCall.Infrastructure → PackCall.Core
PackCall.Api           → PackCall.Core, PackCall.Operators, PackCall.Infrastructure
PackCall.Worker        → PackCall.Core, PackCall.Operators, PackCall.Infrastructure
PackCall.Migrator      → PackCall.Infrastructure
```

Проверено `rg ProjectReference` по `src/*.csproj` и публикацией Migrator: в публикации только
Core, Infrastructure, Migrator; `PackCall.Operators.dll` отсутствует. `Operators` и
`Infrastructure` не ссылаются друг на друга.

| Контракт | Где объявлен | Потребители в продукте |
| --- | --- | --- |
| `OperatorKey` | Core/Sending | Core-репозитории, каталог и `DeliveryProcessingService`; Infrastructure (`DeliveryRepository`, регистрация); Operators (все модули, каталог, конфигурация); Worker (`DeliveryWorker`); ключи Keyed DI |
| `ISendQuotaStore` | Core/Sending | реализация `PostgresSendQuotaStore` и регистрация в Infrastructure; `TelegramQuota`/`TelegramBotModule` в Operators — потребители |
| `SendException` | Core/Sending | `TestOperatorExceptions` в Operators (наследование); `DeliveryWorker` в Worker (обработка и измерение) |
| `IOperatorReadiness` | Core/Sending | keyed-маркер `KeyedChannelOperatorAvailability` и `TelegramBotModule` в Operators; Infrastructure-адаптер доступности; Worker использует готовность групп |
| `OperatorMeasurementProfile` | Core/Diagnostics | `MeasurementHost` в Infrastructure (потребитель); `IOperatorModule`, `OperatorModules`, `TestOperatorSettings` в Operators (поставщики) |
| `CampaignMessageValidationException` | Core/Exceptions | `CampaignService` в Core (выбрасывает); `CampaignsController` в API (преобразует в `ValidationProblemDetails`) |
| `PackCallEnvironment` | Core/Hosting | Infrastructure (маркер, конфигурация, `SchemaGate`, хосты), Operators (модули, настройки), точки входа API/Worker/Migrator |
| `PackCallConfigurationException` | Core/Hosting | Infrastructure (проверка конфигурации/маркера), Operators (каталог и настройки), Worker (`WorkerReadinessGate`), API и Migrator |
| `IWorkerOperatorInitializer` | Operators | `TelegramBotModule` (реализует); `WorkerReadinessGate` в Worker (вызывает `PrepareAsync` после `SchemaGate`) |
| `IOperatorModule` | Operators | `EmailMockAgnosticModule`, `EmailMockAgnosticHttpModule`, `TelegramBotModule` (реализуют); `OperatorCatalog`, `OperatorModules`, `OperatorConfiguration` — оркестрация |
| `SendQuotaStoreException` | Core/Exceptions | `PostgresSendQuotaStore` (создаёт), `TelegramSender` в Operators (обрабатывает безопасную причину) |

Для проверки границ и потребителей использованы `rg -n "\b<Type>\b" src -g '*.cs'`,
`rg -n ProjectReference -g '*.csproj' src tests` и вывод `dotnet publish` Migrator.

## 7. Ограничения и риски

- Замер покрывает 50 000 доставок, а не 1 млн; #27 и заявка на 1M/ч не закрываются.
- По одному запуску на версию: разность +6,02% по драйверу и +3,63% по БД — наблюдаемые
  значения, а не доказательство устойчивого ускорения. Для вывода о регрессии нужна серия.
- Окна драйвера и БД имеют разную длительность (≤~1,6 с) из-за опроса и разницы часов;
  методика одинакова для обеих версий, приведены оба окна.
- Драйверы baseline и итога используют собственные версии `scripts/performance`; отличие —
  путь к эмулятору и состав `source_sha256`, параметры профиля совпадают.
- `repeat-captures` — нижняя оценка (журнал захватов неатомарен).
- SM-6 и mixed проверяют тестовые эмуляторы/транспорт без реальной отправки; реальные
  отправители и секреты не использовались. Сырые артефакты вне Git, воспроизводимость
  обеспечивается командами и SHA в этом отчёте.

## 8. Воспроизведение

```powershell
# из чистого checkout итогового SHA
dotnet build PackCall.slnx -c Release
python scripts/ci/check_utf8_sources.py
python -m unittest discover -s tests/tools/ci -p "test_*.py" -v
python -m unittest discover -s tests/tools/operators -p "test_*.py" -v
uv run --python 3.11 --with pytest==9.2.0 --with jsonschema==4.26.0 `
  python -m pytest tests/tools/performance -q --junitxml=artifacts/python-offline-epic98.xml
python scripts/ci/check_junit.py --forbid-skipped artifacts/python-offline-epic98.xml
python scripts/performance/postgres_tests.py
python tests/acceptance/workers/sm6/run.py
python tests/acceptance/workers/sm6/run_bc.py

# Telegram mixed по README tests/acceptance/telegram/README.md, затем:
python -B tests/acceptance/telegram/mixed.py <project>

# замер на чистом checkout каждого SHA (для baseline — его собственный run.py)
python scripts/performance/run.py --profile small-http --count 50000 --workers 2

# сверка тома сеанса и анализ (после run.py, до cleanup):
python scripts/performance/analyze.py --session <session>
```

Для сверки уникальных `Sent` использован запрос из раздела 4 к тому сеанса:
`count(DISTINCT delivery_id)` по `delivery_status_journal` с `new_status=2`, `count(*)` по
`deliveries` с `delivery_status=2/-1` и `status` кампании. Сводка сверки —
`artifacts/performance/epic98-50k/<label>/verification.json`.
