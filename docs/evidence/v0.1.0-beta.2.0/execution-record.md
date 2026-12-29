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
