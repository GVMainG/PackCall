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
