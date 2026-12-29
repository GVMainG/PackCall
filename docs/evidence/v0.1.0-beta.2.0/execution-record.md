# Проверки задач v0.1.0-beta.2.0

## Задача 2.1 (#144): синхронный импорт контактов

- Дата: 2026-12-29.
- Коммит: `b33f178e722ac1eeae3f25b582b4697e337cb59e` (ветка `dev`).
- Рабочее дерево на момент прогона чистое: `git status --porcelain` пуст.
- Окружение: Windows-хост, Docker Engine 29.8.2 (Linux-контейнеры);
  тесты в `mcr.microsoft.com/dotnet/sdk:10.0` (.NET SDK 10.0.404);
  PostgreSQL `postgres:18.6-alpine3.24` (18.6) в одноразовом контейнере `packcall-dev-144`
  с `POSTGRES_HOST_AUTH_METHOD=trust` в сети `packcall-dev-144-net`.
- Состав: все юнит-тесты и модуль Contacts, включая новые `ContactImportServiceTests` (6)
  и `ContactImportApiPostgresTests` (5): частичный успех, полностью отклонённый пакет,
  лимит 10 000, повтор после потери ответа без дублей, номера записей между пакетами.
- Результат: **Passed: 549, Failed: 0, Skipped: 0** (TRX `task-2.1.trx`).
- Сырой артефакт: `artifacts/dev-144/task-2.1.trx` (вне Git).

Команда воспроизведения (из корня репозитория, PowerShell; контейнер БД уже запущен
и подключён к сети `packcall-dev-144-net`):

```powershell
docker run --rm --network packcall-dev-144-net -w /work `
  -e PACKCALL_TEST_POSTGRES='Host=packcall-dev-144;Database=postgres;Username=postgres;Pooling=false' `
  -e ConnectionStrings__Postgres='Host=packcall-dev-144;Database=postgres;Username=postgres;Pooling=false' `
  -e PACKCALL_ENVIRONMENT=test -e TEST_SENDER_MODE=inprocess `
  --mount type=bind,source=$PWD,target=/source,readonly `
  --mount type=bind,source=$PWD\artifacts\dev-144,target=/results `
  mcr.microsoft.com/dotnet/sdk:10.0 sh -ec "tar -C /source --exclude=bin --exclude=obj -cf /tmp/source.tar config src tests; tar -xf /tmp/source.tar; dotnet test tests/PackCall.Test --filter 'Category=Unit|Module=Contacts' --logger 'trx;LogFileName=task-2.1.trx' --results-directory /results"
```

Подготовка одноразовой БД:

```powershell
docker network create packcall-dev-144-net
docker run -d --name packcall-dev-144 --network packcall-dev-144-net `
  -e POSTGRES_HOST_AUTH_METHOD=trust postgres:18.6-alpine3.24
```

Примечание: локальный Windows testhost в этой сессии блокируется песочницей
(Win32Exception 5 при открытии родительского процесса), поэтому прогоны выполняются
в Linux SDK-контейнере — штатном пути репозитория (`scripts/performance/postgres_tests.py`).

## Задача 2.2 (#144): пакеты JSON/CSV в панели и повтор без дублей

- Дата: 2026-12-29.
- Коммит: `a7a6e2f6d3e1eb7798cc1008a246b6848c243d2d` (ветка `dev`).
- Рабочее дерево на момент прогона чистое: `git status --porcelain` пуст (зафиксировано раннером).
- Окружение: Windows-хост, Docker Engine 29.8.2; .NET-тесты в `mcr.microsoft.com/dotnet/sdk:10.0`
  (.NET SDK 10.0.404) с PostgreSQL `postgres:18.6-alpine3.24`; приёмка панели — изолированный
  Compose-стенд `docker-compose.test.yml` (эмуляторы Email и Telegram), Python 3.14 venv
  `$HOME/.venvs/packcall-ui`, Playwright 1.66.1, системный Chrome 159.0.8154.113 (headless).
- Состав .NET: все юнит-тесты и модуль Contacts, включая сценарий файла из 10 001 записи
  (`FileOf10001RecordsReportsSkipsAcrossPacketsAndRetryCreatesNoDuplicates`): ошибочны первая
  и последняя записи, запись 9999 дублирует запись 2; номера пропусков 1, 9999, 10001,
  сохранено 9998, повторная загрузка обоих пакетов не создаёт дублей.
- Результат .NET: **Passed: 550, Failed: 0, Skipped: 0** (TRX `contacts-after-batch.trx`).
- Приёмка панели: **29 проверок, 0 падений**, включая S25-import-json (10 001 запись через
  файл в панели, последовательные пакеты 1 и 10001, повтор без дублей), S26-import-csv
  (кавычки, запятые, пустые клетки, номера пропусков 2, 3, 4), S27-import-interrupt
  (потеря ответа второго пакета: сервер сохранил 10 001, панель отметила «Импорт не завершён»,
  продолжение без дублей). OKR-1: 15 пар + `GET /api/operators` + `POST /api/contacts/import`.
- Сырые артефакты: `artifacts/dev-144/contacts-after-batch.trx`, `artifacts/dev-144/import-batch.trx`
  и `tests/acceptance/ui/run-20261229-120125/` (results.json, commands.jsonl) — вне Git.

Команды воспроизведения (из корня репозитория):

```powershell
# .NET: одноразовая БД packcall-dev-144 в сети packcall-dev-144-net (подготовка — в записи 2.1)
docker run --rm --network packcall-dev-144-net -w /work `
  -e PACKCALL_TEST_POSTGRES='Host=packcall-dev-144;Database=postgres;Username=postgres;Pooling=false' `
  -e ConnectionStrings__Postgres='Host=packcall-dev-144;Database=postgres;Username=postgres;Pooling=false' `
  -e PACKCALL_ENVIRONMENT=test -e TEST_SENDER_MODE=inprocess `
  --mount type=bind,source=$PWD,target=/source,readonly `
  --mount type=bind,source=$PWD\artifacts\dev-144,target=/results `
  mcr.microsoft.com/dotnet/sdk:10.0 sh -ec "tar -C /source --exclude=bin --exclude=obj -cf /tmp/source.tar config src tests; tar -xf /tmp/source.tar; dotnet test tests/PackCall.Test --filter 'Category=Unit|Module=Contacts' --logger 'trx;LogFileName=contacts-after-batch.trx' --results-directory /results"

# Приёмка панели (изолированный стенд, сборка образов, teardown с томом)
& "$HOME/.venvs/packcall-ui/Scripts/python.exe" tests/acceptance/ui/run.py
```

## Задача 2.7 (#135): проверки кандидата v0.1.0-beta.2.0

- Дата: 2026-12-29. Кандидат: `53ca93f1cc6f9bfff7e31a1ae098c0abe36edc53` (ветка `test`),
  единственный коммит на базе master `06b4a8a37b8dc1b960ad67f14a0e73fcd067ed6e`.
- Диапазон dev: `f0d2a8ab16175aa282efd22ee15c768a072d343e..d1a8bcd07e8716c61bb6bb3d1a92dd5b389ea080`
  (трейлеры `PackCall-Dev-From`/`PackCall-Dev-To` в коммите кандидата).
- Локальный полный прогон: Test-ВМ `packcall-test` (Ubuntu, Linux 6.8.0-107-generic),
  чистая копия `~/packcall-release` на SHA кандидата (`git status --porcelain` пуст),
  `checks.py all --output ~/release-report-beta2`: **passed**, 17 команд exit 0, 255 с;
  .NET SDK 10.0.405, Docker 29.4.0, Python 3.12.3; полный набор .NET и образы.
  Сводный отчёт: `artifacts/release-local-beta2/report.json` (вне Git), сырые
  `full.trx`/`python.xml` там же и на ВМ.
- GitHub Actions: run [52516435292](https://github.com/GVMainG/PackCall/actions/runs/52516435292),
  все обязательные задания success: проверки исходников, публикация комплекта в GHCR,
  сверка по digest, изолированный Runner (rootless, ephemeral `packcall-isolated-vm105-b2t`).
  Переносимость пропущена: трейлер `PackCall-Verify-Portability` не добавлен в кандидат.
- Стенд test (изолированный Runner): **passed** — миграции и панель, смешанная кампания
  Sent/Sent, запрет внешнего трафика эмуляторов, восстановление Worker, очистка.
  Отчёт: `artifacts/dev-144/gh/stand/report.json`; образы по digest, комплект
  `ghcr.io/gvmaing/packcall-candidate@sha256:0cd80ed1957c773f05ef3553872cd157717ccc76be9cf2b7d85b0dd6484ff2b`.
- Репетиция на Test-ВМ (проекты `packcall-rehearsal-b2`, `packcall-rollback-b2`,
  `packcall-restore-b2`, порты 18082/18083, операторы выключены):
  комплект `packcall-v0.1.0-beta.2.0.zip` проверен `sha256sum -c SHA256SUMS`;
  чистая установка: migrator exit 0, `GET /api/operators` = `[]`, панель 200, маркер `prod`;
  контакт `Rehearsal B2` создан и сохранён при обновлении тем же комплектом;
  обновление beta.1 → beta.2 применяет `CampaignIdempotency` и сохраняет контакт;
  прямой откат прежним комплектом на новой схеме блокируется SchemaGate
  («Схема содержит неизвестные миграции») — штатный путь отката по publish.md:
  дамп до обновления восстановлен в отдельный проект с комплектом beta.1,
  старый API работает и контакт сохранён; дамп после обновления восстановлен
  в чистый том (маркер `prod`, контакт, миграция на месте); все проекты удалены с томами.
- Продвижение в master и публикация тега выполняются только после подтверждения владельца.

### Продвижение и публикация (подтверждение владельца 2026-12-29)

- Продвижение: `release.py promote --commit 53ca93f1cc6f9bfff7e31a1ae098c0abe36edc53
  --local-report artifacts/release-local-beta2/report.json --apply` — fast-forward
  master до кандидата; master и test совпали.
- GitHub master: run [52520246907](https://github.com/GVMainG/PackCall/actions/runs/52520246907)
  success (проверки исходников, сверка комплекта по digest, изолированный Runner
  `packcall-isolated-vm105-b2m`); публикация образов на master пропущена, комплект
  взят из test-прогона того же SHA.
- Публикация: `release.py publish --commit 53ca93f1cc6f9bfff7e31a1ae098c0abe36edc53
  --tag v0.1.0-beta.2.0 --local-report artifacts/release-local-beta2/report.json
  --notes docs/releases/v0.1.0-beta.2.0.md --output artifacts/release-kit-beta2 --apply`.
- Аннотированный тег `v0.1.0-beta.2.0` указывает на коммит
  `53ca93f1cc6f9bfff7e31a1ae098c0abe36edc53`; GitHub Release — prerelease,
  активы `packcall-v0.1.0-beta.2.0.zip` (102439 байт) и `SHA256SUMS`.
- Сверка: SHA тега = SHA master = SHA test = SHA локального отчёта = SHA манифеста;
  digest образов в манифесте совпадают со стендовым отчётом.
- Заметки: [docs/releases/v0.1.0-beta.2.0.md](../../releases/v0.1.0-beta.2.0.md).

## Задача 2.6 (#147): окружение и одно окно подтверждения запуска

- Дата: 2026-12-29.
- Коммит: `e1feb178fb08a3a4cf8afd26319bdaf7f06461c1` (ветка `dev`).
- Рабочее дерево на момент прогона приёмки чистое (зафиксировано раннером).
- Окружение: то же, что в записи 2.2 (SDK-контейнер 10.0.404, PostgreSQL 18.6;
  приёмка — Chrome 159.0.8154.113, Playwright 1.66.1, Python 3.14.5).
- Состав .NET: все юнит-тесты и модуль Campaigns, включая `CampaignReachApiPostgresTests`:
  три контакта с двумя, одним и нулём доступных каналов дают охват 2 при трёх выбранных
  (ручная выборка и режим all), `GET /api/environment` возвращает настроенное значение
  и unknown без настройки.
- Результат .NET: **Passed: 626, Failed: 0, Skipped: 0** (TRX `reach-final.trx`).
- Приёмка панели: **32 проверки, 0 падений**, включая S30-confirmation-reach: шапка
  «Окружение: test», окно подтверждения с названием, окружением, сообщением,
  «Контактов: 3» и «Планируемый охват: 2», кнопка «Отправить»; «Отмена» сохраняет
  черновик без запроса старта; подтверждение запускает ровно один старт.
- Дефект, найденный приёмкой и исправленный в этом SHA-ряде: Enter в поле поиска
  аудитории отправлял форму черновика (коммит d5cd980); S30 содержит регрессию.
- Сырые артефакты: `artifacts/dev-144/reach-final.trx`, `tests/acceptance/ui/run-20261229-122906/` — вне Git.

Команды воспроизведения (из корня репозитория):

```powershell
docker run --rm --network packcall-dev-144-net -w /work `
  -e PACKCALL_TEST_POSTGRES='Host=packcall-dev-144;Database=postgres;Username=postgres;Pooling=false' `
  -e ConnectionStrings__Postgres='Host=packcall-dev-144;Database=postgres;Username=postgres;Pooling=false' `
  -e PACKCALL_ENVIRONMENT=test -e TEST_SENDER_MODE=inprocess `
  --mount type=bind,source=$PWD,target=/source,readonly `
  --mount type=bind,source=$PWD\artifacts\dev-144,target=/results `
  mcr.microsoft.com/dotnet/sdk:10.0 sh -ec "tar -C /source --exclude=bin --exclude=obj -cf /tmp/source.tar config src tests; tar -xf /tmp/source.tar; dotnet test tests/PackCall.Test --filter 'Category=Unit|Module=Campaigns' --logger 'trx;LogFileName=reach-final.trx' --results-directory /results"

& "$HOME/.venvs/packcall-ui/Scripts/python.exe" tests/acceptance/ui/run.py
```

## Задача 2.3 (#145): поиск и фильтр канала в обеих формах

- Дата: 2026-12-29.
- Коммит: `2777945cfbe8ff2292b96ef8d1b740363ce639c3` (ветка `dev`).
- Рабочее дерево на момент прогона чистое (зафиксировано раннером приёмки).
- Окружение: то же, что в записи 2.2 (SDK-контейнер 10.0.404, PostgreSQL 18.6;
  приёмка — Chrome 159.0.8154.113, Playwright 1.66.1, Python 3.14.5).
- Состав .NET: все юнит-тесты и модуль Contacts, включая `ContactsSearchApiPostgresTests` (4):
  поиск по имени/email/chat ID (один контакт находится по каждому адресу), регистронезависимость,
  буквальные LIKE-символы, фильтр канала с пагинацией и комбинацией с поиском, отказы 400.
- Результат .NET: **Passed: 554, Failed: 0, Skipped: 0** (TRX `search.trx`).
- Приёмка панели: **30 проверок, 0 падений**, включая S28-search: поиск по обоим адресам
  в справочнике и форме кампании с тем же ID, фильтр канала в обеих формах, сохранение
  ручного выбора при смене запроса и пустой выдаче, снимок адреса доставки после смены
  адреса контакта, режим «Все контакты» включает весь справочник.
- Сырые артефакты: `artifacts/dev-144/search.trx`, `tests/acceptance/ui/run-20261229-120837/` — вне Git.
- Фильтр подписки отнесён к beta.6.0 (#162) по условию задачи #145.

Команды воспроизведения — те же, что в записи 2.2 (фильтр `Category=Unit|Module=Contacts`,
TRX `search.trx`; полный прогон приёмки панели).

## Задачи 2.4 и 2.5 (#146): Idempotency-Key и отмена формирования

- Дата: 2026-12-29.
- Коммит: `ac83922359a66927167600c82e3a289ba7d52e14` (ветка `dev`).
- Рабочее дерево на момент прогона приёмки чистое (зафиксировано раннером).
- Окружение: то же, что в записи 2.2 (SDK-контейнер 10.0.404, PostgreSQL 18.6;
  приёмка — Chrome 159.0.8154.113, Playwright 1.66.1, Python 3.14.5).
- Состав .NET: юнит- и интеграционные тесты идемпотентности и отмены, модули Campaigns
  и Migrations: повтор с тем же ключом возвращает прежний ID (включая Forming через
  управляемую гонку публикации), изменённый запрос — 409, конкурентные запросы — один ID
  и одна кампания с 2000 доставок, без ключа — прежний контракт, удаление освобождает ключ;
  отмена выигравшей гонки удаляет кампанию и доставки и завершает создание ошибкой,
  проигравшая отмена сохраняет готовый Draft (409); миграция CampaignIdempotency
  применяется повторно и сохраняет прежние строки.
- Результат .NET: **Passed: 141, Failed: 0, Skipped: 0** (TRX `story-146.trx`).
- Приёмка панели: **31 проверка, 0 падений**, включая S29-cancel-forming: длительность
  формирования, кнопка отмены только в Forming, подтверждённая отмена (204) возвращает
  к списку, проигравшая гонку отмена (409) перечитывает фактический Draft.
- Сырые артефакты: `artifacts/dev-144/story-146.trx`, `tests/acceptance/ui/run-20261229-121826/` — вне Git.

Команды воспроизведения (из корня репозитория):

```powershell
docker run --rm --network packcall-dev-144-net -w /work `
  -e PACKCALL_TEST_POSTGRES='Host=packcall-dev-144;Database=postgres;Username=postgres;Pooling=false' `
  -e ConnectionStrings__Postgres='Host=packcall-dev-144;Database=postgres;Username=postgres;Pooling=false' `
  -e PACKCALL_ENVIRONMENT=test -e TEST_SENDER_MODE=inprocess `
  --mount type=bind,source=$PWD,target=/source,readonly `
  --mount type=bind,source=$PWD\artifacts\dev-144,target=/results `
  mcr.microsoft.com/dotnet/sdk:10.0 sh -ec "tar -C /source --exclude=bin --exclude=obj -cf /tmp/source.tar config src tests; tar -xf /tmp/source.tar; dotnet test tests/PackCall.Test --filter 'FullyQualifiedName~Idempotency|Module=Campaigns|Module=Migrations' --logger 'trx;LogFileName=story-146.trx' --results-directory /results"

& "$HOME/.venvs/packcall-ui/Scripts/python.exe" tests/acceptance/ui/run.py
```
