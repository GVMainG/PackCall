# Проверки PackCall

Все команды ниже выполняются из корня репозитория. C# требует .NET SDK 10; Python offline-проверки — Python 3.11+. Для offline performance suite установите jsonschema: `python -m pip install -r scripts/performance/requirements.txt`. Для HTTP contract оператора установите зависимости из `tests/acceptance/operators/requirements.txt`.

| Вид | Модуль и расположение | Команда | Ожидаемый результат / зависимости |
|---|---|---|---|
| Unit C# | `tests/PackCall.Test/Unit/<Module>` | `dotnet test tests/PackCall.Test --filter "Category=Unit"` | Все выбранные проверки проходят; PostgreSQL, Docker и внешний HTTP не нужны |
| Integration C# | `tests/PackCall.Test/Integration/<Module>` | `dotnet test tests/PackCall.Test --filter "Category=Integration"` | Локальный HTTP, файловая система, host; PostgreSQL-проверки требуют `PACKCALL_TEST_POSTGRES` |
| SM-2 (FR-9) | `Integration/Campaigns` | `dotnet test tests/PackCall.Test --filter "FullyQualifiedName~CampaignAudiencePostgresTests&#124;FullyQualifiedName~StartRejectsMissingOperatorBeforeWorkerCanCapture" --logger trx` | С выделенной PostgreSQL БД проходят три случая. В выводе теста Worker ожидаются 2 попытки по 2 ID, 0 повторов и вызовов вне выборки, 1 Sent и 1 Failed. Смешанная кампания остаётся Draft |
| C# по модулю | Api, Campaigns, Deliveries, Workers, Operators, Measurements | `dotnet test tests/PackCall.Test --filter "Module=Workers"` | Можно сочетать: `"Category=Unit&Module=Workers"` |
| C# с изолированной БД | `tests/PackCall.Test` | `python scripts/performance/postgres_tests.py` | Docker Engine в режиме Linux containers. Скрипт применяет миграции к временной БД, запускает весь набор в контейнере .NET SDK 10 и проверяет TRX на пропуски |
| Offline Python | `tests/tools/performance` | `python -m pytest tests/tools/performance -q` | Проверки инструментов анализа, чтения и сбора (`jsonschema`, `pytest` из `scripts/performance/requirements.txt`); отчёт JUnit проверяется на пропуски |
| Offline Python | `tests/tools/operators` | `python -m unittest discover -s tests/tools/operators -p "test_*.py" -v` | Матрица Compose-профилей двух файлов (test/prod, dcproj, env-шаблон) и harness-проверки с mock-процессами |
| Offline Python | `tests/tools/ci` | `python -m unittest discover -s tests/tools/ci -p "test_*.py" -v` | Проверки UTF-8 и валидаторов отчётов TRX/JUnit |
| Contract Python | `tests/acceptance/operators/operator_contract.py` | `python tests/acceptance/operators/operator_contract.py` | 5 тестов ASGI, без Docker |
| Acceptance | `tests/acceptance/workers/lifecycle` | См. [README](acceptance/workers/lifecycle/README.md) | Docker Engine, Compose, SDK; последовательность подготовки БД обязательна |
| Acceptance | `tests/acceptance/workers/coordination` | См. [README](acceptance/workers/coordination/README.md) | Docker Engine, Compose, SDK; независимые worker-процессы, recovery и lease fence |
| Acceptance | `tests/acceptance/workers/sm6` | См. [README](acceptance/workers/sm6/README.md) | Чистый checkout; recovery, отказ оператора, остановка Worker и устаревшая запись |
| Acceptance | `tests/acceptance/operators` | Полный порядок: [operators/README.md](acceptance/operators/README.md) | Python 3.11+, фиксированный venv для privacy, Docker Engine, Compose, SDK; отдельные run/config_matrix/precedence/privacy/prod_compose/retention/late_http/shutdown и W22 dependencies |
| Acceptance | `tests/acceptance/ui` | `python tests/acceptance/ui/run.py` | Python 3.11+ venv (`playwright` из `acceptance/ui/requirements.txt`), Docker Engine, Compose, системный Chrome/Edge; изолированный test-стенд с эмуляторами, отчёт OKR-1 15/15, подробнее: [acceptance/ui/README.md](acceptance/ui/README.md) |
| Acceptance измерений | `tests/acceptance/measurements` | `python tests/acceptance/measurements/postgres_repeat.py` | Реальный изолированный PostgreSQL в Docker; fixture удаляет только свой контейнер |
| Smoke измерений | `tests/acceptance/measurements` | `python tests/acceptance/measurements/crash_smoke.py` | SDK и Docker; SIGKILL и сохранённый префикс телеметрии |
| Smoke измерений | `tests/acceptance/measurements` | `python tests/acceptance/measurements/resource_smoke.py` | Docker; реальные collector-снимки |
| Smoke измерений | `tests/acceptance/measurements` | `python tests/acceptance/measurements/control_smoke.py` | Docker и SDK; stop/cleanup владельца сессии |
| Smoke измерений | `tests/acceptance/measurements` | `python tests/acceptance/measurements/stall_smoke.py` | Docker и SDK, восстановление завершения кампании после сбоя записи журнала |
| Smoke измерений | `tests/acceptance/measurements` | `python tests/acceptance/measurements/two_worker_crash.py` | Docker и SDK; малая нагрузка, два worker и SIGKILL |

`PACKCALL_TEST_POSTGRES` должен указывать на выделенную тестовую PostgreSQL БД с правами создания/удаления схем. Каждый PostgreSQL тест создаёт отдельную случайную схему и удаляет её при disposal. При отсутствии строки подключения тесты явно пропускаются; это неполная проверка. Коллекция `Measurement` сохраняет сериализацию сценариев измерений.

Фикстуры: HTTP servers и email JSON — `tests/acceptance/operators/fixtures/` и `tests/acceptance/operators/email-fixtures.json`; clock shim — `tests/acceptance/workers/coordination/fixtures/`. Общее C# окружение PostgreSQL и HTTP server — `tests/PackCall.Test/Integration/Support`; общие fake-объекты — `tests/PackCall.Test/Support`.

Для простых подмен в `PackCall.Test` используйте FakeItEasy. Настраивайте строгие двойники через `A.Fake<T>(options => options.Strict())`, чтобы неожиданный вызов вызвал исключение. Отдельно проверяйте аргументы и число вызовов. Для одного ожидаемого вызова используйте `MustHaveHappenedOnceExactly()`, для отсутствия вызовов — `MustNotHaveHappened()`. Общие часы `TestTime` и `TestLeaseClock`, журнал `FakeJournal` и доступность операторов `TestOperators` лежат в `tests/PackCall.Test/Support`. В интеграционных тестах используйте реальные HTTP-фикстуры и PostgreSQL.

Инструменты запуска, сбора и анализа, SQL, schema, examples и probe остаются в [scripts/performance](../scripts/performance/README.md). Исторические пути выходных артефактов `story-*` сохранены. Скрипты приёмки сохраняют прежние границы владения ресурсами; перед удалением стенда используйте инструкции соответствующего runner.

Приёмка работает с контактами, email-каналами и снимками новой схемы. Публичный маршрут `/api/recipients` и поля `recipient_id` и `recipient_email` в запросе HTTP email-оператора сохраняют совместимость. [Контракт](../docs/api/README.md#совместимость-с-beta2). Для 300k подготовки без отправок и малого профиля см. [команды performance](../scripts/performance/README.md). Воспроизведение baseline beta.2 использует отдельный чистый checkout тега и отдельную тестовую БД.

Проекты для запуска отдельных процессов:

- [PackCall.Worker.Probe](PackCall.Worker.Probe/PackCall.Worker.Probe.csproj) используется в [сценариях остановки worker](acceptance/workers/lifecycle/README.md).
- [PackCall.Workers.Acceptance](PackCall.Workers.Acceptance/PackCall.Workers.Acceptance.csproj) публикуется [Dockerfile координации](acceptance/workers/coordination/Dockerfile).

## История реорганизации

Свидетельства реорганизации тестов (TRX-отчёты и снимки сравнения) в репозитории не хранятся: они удалены при чистке истории. Актуальная структура наборов описана выше.
