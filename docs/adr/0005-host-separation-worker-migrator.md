# ADR 0005 — Вынесение обработки доставок и миграции схемы в отдельные процессы

- **Статус:** принято (реализовано)
- **Дата решения:** 2026-10-26 (коммит `27af5c5`); записано 2026-12-16 по истории git
- **Связи:** AD-1, AD-4 · [ADR 0003](0003-telegram-modes-1m-profile.md)

## Контекст

Цикл обработки доставок изначально жил внутри веб-хоста Api: коммит `ce6d776` «feat: запустил фоновую обработку доставок» (2026-10-12) добавил `src/PackCall.Api/Background/DeliveryWorker.cs` (+144 строки) и `AddHostedService` в Program.cs; миграции схемы применялись при старте Api (`Database.MigrateAsync`). Шаблонный проект Worker к тому моменту был удалён как неиспользуемый (`5f50c7d`, 2026-09-22; `ffa95f9`, 2026-10-07). Рестарт веб-хоста затрагивал фоновую обработку, а применение миграций было привязано к старту Api.

## Решение

Коммит `27af5c5` «feat: Вынес обработку доставок и миграции схемы в отдельные процессы.» (2026-10-26) разделил хосты:

- **Worker** — отдельный generic-host без веб-сервера; `DeliveryWorker.cs` перенесён из Api (R083), `DeliveryWorkerOptions.cs` (R097); из Api/Program.cs удалены `AddHostedService<DeliveryWorker>` и стартовый `Database.MigrateAsync`.
- **Migrator** — одноразовый процесс применения EF-миграций (`MigrateAsync`), завершает работу; в Compose Api и Worker стартуют только после его успешного завершения (`condition: service_completed_successfully`), `stop_grace_period` 40s, worker `restart: unless-stopped`, migrator `restart: "no"`.
- **Общий слой композиции — Infrastructure**: `Hosting/PackCallHosting.cs`, `Hosting/SchemaGate.cs`, `PostgresLeaseClock.cs`, `Core/ILeaseClock.cs`; регистрации `AddStorage`/`AddCampaignManagement`/`AddDeliveryProcessing` вместо прежнего `AddInfrastructure`. Каждый хост перед запуском проверяет историю миграций через SchemaGate в режиме чтения, без записи в БД.

## Почему

Независимые жизненные циклы процессов — приёмочное требование, зафиксированное тем же коммитом: `tests/acceptance/story-2-1-worker/lifecycle.py` (кампания «W21 independent lifecycle») проверяет `apiRestartWorkerUnchanged` (рестарт Api не меняет владельца доставок), `workerRestartApiUnchanged` (рестарт Worker не трогает Api), удержание аренды при рестарте Worker и `terminalNoResend` (без повторных отправок). Координация между процессами — только PostgreSQL (AD-1): брокер/очередь отклонены ([ADR 0003](0003-telegram-modes-1m-profile.md): «Multi-worker не требует новой архитектуры: состояние и координация — только PostgreSQL»); время закрепления сверяется по часам БД `clock_timestamp()` (AD-4), что исключает clock skew между процессами. Graceful shutdown Worker — `HostOptions.ShutdownTimeout` 30s.

## Последствия

Масштабирование обработки — процессами Worker, а не брокером; миграции применяются отдельным одноразовым шагом до старта хостов. Возврат цикла доставок в Api или миграций в старт Api — архитектурный разворот, требующий пересмотра приёмочных гарантий W21 и AD-1/AD-4. Конфиг цикла позже стал общим: `DeliveryWorkerOptions` перенесён в Infrastructure/Hosting (`2ead6a4`, 2026-11-22).
