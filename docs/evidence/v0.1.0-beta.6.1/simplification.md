# Сравнение упрощений v0.1.0-beta.6.1

Изменения проверяются отдельно от исправлений поведения. Сохранение гарантий важнее числа удалённых строк.

## #190 Фильтр подписки и отмена Forming

- База: `99df2d08cda9affbc166dd8be1be7e38333f9e71`.
- `ContactRepository.cs`: 202 → 196 строк, сокращение 6 строк. Одна проверка `Any` сравнивает наличие подходящей сессии с `subscribed.Value` внутри условия адреса Telegram.
- `CampaignRepository.cs`: 448 → 445 строк, сокращение 3 строк. `DeleteIfFormingAsync` возвращает задачу существующего `TryCancelFormingAsync` и не использует её логический результат.
- Сохранены фильтры `true`, `false` и без фильтра, контакт только с email, другой бот, смена адреса, отписка, конкуренция отмены и токен вызывающего кода.
- До: `artifacts/ci/issue-190-before-99df2d0/before.trx` — 27 passed, 0 failed, 0 skipped.
- После: `artifacts/ci/issue-190-after/after.trx` — 27 passed, 0 failed, 0 skipped.
- Команда: `dotnet test tests/PackCall.Test --filter "FullyQualifiedName~ContactsSearchApiPostgresTests|FullyQualifiedName~CampaignCancelApiPostgresTests|FullyQualifiedName~CampaignCancelTests|FullyQualifiedName~CampaignFormationPostgresTests|FullyQualifiedName~CampaignLifecyclePostgresTests"` на стенде SDK 10 и PostgreSQL 18.6.

## #191 Номер зарегистрированной попытки

- Тег `v0.1.0-beta.6.0` (`e05a4719a9a6fdfd4ea349ab6d80377bcacd20c8`): 57 тестов. База сравнения непосредственно до правки: `bdc300aeb35dc43530af85961b4b038b344aad94`.
- `DeliveryRepository.cs`: 540 → 536 строк. PostgreSQL выполняет один атомарный `UPDATE`; возвращаемый набор сокращён с 24 столбцов `deliveries` до одного `attempt_count`. Обе версии выполнили 81 команду регистрации в одинаковом наборе тестов по журналу PostgreSQL с `log_statement=all`.
- До и после прошли 59 тестов, 0 пропусков. Проверены номер попытки, истечение закрепления и кампании, поздний успех, цепочки повторов, смена адреса, отписка и задержка записи после ответа оператора.
- Отчёты: `artifacts/ci/beta61-epic179/191-{release-base,before,after}/run-1.trx`. Для воспроизведения на SDK 10 и чистой PostgreSQL 18.6 применить миграции и запустить:

```bash
dotnet run --project src/PackCall.Migrator
dotnet test tests/PackCall.Test --filter "FullyQualifiedName~DeliveryAttemptRegistrationPostgresTests|FullyQualifiedName~TelegramSubscriptionDeliveryPostgresTests|FullyQualifiedName~CampaignRetryPostgresTests|FullyQualifiedName~CampaignExpiryPostgresTests|FullyQualifiedName~DeliveryRetryPostgresTests|FullyQualifiedName~DeliveryResultLeasePostgresTests|FullyQualifiedName~DbResiliencePostgresTests|FullyQualifiedName~LateSuccessPostgresTests" --logger trx
```

## #192 Конструкторы и повторяющиеся проверки

- Тег сравнения `v0.1.0-beta.6.0` (`e05a4719a9a6fdfd4ea349ab6d80377bcacd20c8`). База непосредственно до правки: `51d91d53140d63c0565cda06c8cc55945e71b03a`.
- `DeliveryProcessingService.cs`: 530 строк в теге, 533 до правки, 514 после. Первичный конструктор сохранил шесть `readonly`-полей, имена параметров, `TimeProvider.System` и 30 секунд по умолчанию. Запись одной строки использует одиночный метод журнала. Пустой пакет пропускается, отмена передаётся вызывающему коду, ошибка журнала после записи результата видна в метриках.
- Во всех затронутых файлах `src`: 1467 строк в теге, 1470 до правки, 1444 после. Сохранены сообщения исключений и `InnerException`, изменяемые коллекции EF, лимит серий и `checked`. Старый и новый отпечатки используют общий результат сортировки, с прежним порядком полей и отдельным представлением всей аудитории и бюджета.
- Параметры страницы проверяются до отмены. Отдельная проверка переполнения у списка получателей следует после отмены. Правила смещения у остальных списков определяют их репозитории.
- До правки прошли 123 теста, после 126, без пропусков. Добавлены проверки старого ключа с переупорядоченным списком и выбранными операторами, приоритета ошибок страницы и сохранения серии после переполнения.
- Отчёты: `artifacts/ci/beta61-epic179/192-{before,after}/run-1.trx`. Повторить на SDK 10 и PostgreSQL 18.6 после миграций:

```bash
dotnet test tests/PackCall.Test --filter "FullyQualifiedName~DeliveryProcessing|FullyQualifiedName~DeliveryMeasurementTests|FullyQualifiedName~WorkerMeasurementTests|FullyQualifiedName~MeasurementCollectorTests|FullyQualifiedName~DeliveryJournalPostgresTests|FullyQualifiedName~DbResiliencePostgresTests|FullyQualifiedName~CampaignServiceTests|FullyQualifiedName~CampaignIdempotency|FullyQualifiedName~CampaignAudiencePostgresTests|FullyQualifiedName~PaginationContractPostgresTests|FullyQualifiedName~CampaignEditApiPostgresTests" --logger trx
```

## #193 Сводка и горячие участки

База выпуска `v0.1.0-beta.6.0` (`e05a4719a9a6fdfd4ea349ab6d80377bcacd20c8`). Сравнение на `7947b9b6b6d55c906eb055cf910ed5b2ea979dbf` и `651097a55461cba97d022981988130bcbfdd396a`. 2 января 2027, Linux-контейнеры SDK 10.0.404 и PostgreSQL 18.6, Docker 29.8.2. По 10 прогревов и 60 замеров на сценарий, последовательно на одинаковом синтетическом наборе. Задержка включает чтение сводки целиком, выделения измерены по процессу.

| Сценарий | Чтения SQL до → после | p50, мс | p95, мс | Байт на операцию |
|---|---:|---:|---:|---:|
| Пустая кампания | 6 → 4 | 2,973 → 2,207 | 3,709 → 2,527 | 84 750 → 62 653 |
| 4 000 ожидающих доставок, 2 000 контактов | 6 → 4 | 4,560 → 3,319 | 5,200 → 3,707 | 85 564 → 63 134 |
| 4 000 доставок в шести статусах, с проверкой маршрутов | 7 → 5 | 7,862 → 6,612 | 9,332 → 8,056 | 121 539 → 97 761 |
| Пустой ответ Telegram `getUpdates` | — | 0,433 → 0,200 | 1,577 → 0,243 | 1 081 915 → 5 129 |

- Включены один агрегат с `count FILTER` и `count DISTINCT` внутри `RepeatableRead` и один HTTP-транспорт на экземпляр маршрута. Транспорт сохраняет сроки 30 с для опроса и 5 с для ответа. На 60 опросах использовано 60 → 1 TCP-соединение. JSON читает собственный буфер с пределами 1 048 576 и 4 096 байт. Проверены ответы на границе лимита и с лишним байтом, с заголовком длины и без него.
- Пакетный импорт оставлен прежним. При 100 контактах обычный путь вызвал одно сохранение (62,5 мс, 3,35 МБ), принудительная гонка за один адрес — 101 сохранение (1 350,1 мс, 20,95 МБ). Пропуск остался на исходной позиции, получили 99 записей импорта и одну запись конкурента. Частота таких гонок на рабочем трафике неизвестна.
- Запрос пропусков журнала сохранён. Предварительный отбор доставок при 503 990 строках журнала выиграл на небольшой кампании (142,2 → 42,8 мс p50, 1 000 доставок), проиграл на большой (179,5 → 255,7 мс, 100 000 доставок). Обе версии вернули одинаковые пропуски посередине журналов и исключили строки без номера. Планы и данные создаёт [сценарий PostgreSQL](measurements/journal-plans.sql).
- Относительно `dev` непосредственно до правки `CampaignRepository.cs` сократился с 445 до 443 строк. Шесть затронутых файлов `src`: 1012 строк в теге, 1010 до, 1023 после. Прирост связан с ограниченным чтением ответов.
- Пройдено 155 → 160 точечных проверок и по 4 изолированных замера, без пропусков. Отчёты `artifacts/ci/beta61-epic179/193-{before-final,after,isolated-before,isolated-after}/run-1.trx`, план `journal-plans.log`.

Для воспроизведения скопируйте [зонд](measurements/Epic179Probe.cs) в `tests/PackCall.Test/` отдельных временных копий обоих SHA и задайте `PACKCALL_TEST_POSTGRES` для изолированной PostgreSQL. После миграций выполните:

```bash
dotnet test tests/PackCall.Test --filter "FullyQualifiedName~Epic179Probe" --logger 'trx;LogFileName=probe.trx'
dotnet test tests/PackCall.Test --filter "FullyQualifiedName~CampaignReachApiPostgresTests|FullyQualifiedName~TelegramRegistrationTransportTests|FullyQualifiedName~TelegramSubscriberWorkerTests|FullyQualifiedName~ContactImportApiPostgresTests|FullyQualifiedName~ContactPostgresTests|FullyQualifiedName~DeliveryJournalPostgresTests|FullyQualifiedName~CampaignRetryPostgresTests|FullyQualifiedName~OperatorHttpTests|FullyQualifiedName~TelegramQuotaPostgresTests|FullyQualifiedName~TelegramOperatorDiTests" --logger trx
psql -X -f docs/evidence/v0.1.0-beta.6.1/measurements/journal-plans.sql
```
