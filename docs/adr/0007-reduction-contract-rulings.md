# ADR 0007 — Контрактные решения по итогам исследования сокращения (эпик 6)

- **Статус:** принято (2026-12-16).
- **Дата:** 2026-12-16
- **Связи:** ADR 0001 · ADR 0002 (AD-7, NFR-8) · ADR 0005 · эпик `epic-core-reduction` · четыре прогона `research-*` на коммите `825ba48`.

## Контекст

Четыре прогона исследования сокращения (`research-infrastructure-usage`, `research-api-worker-surface`,
`research-test-support-usage`, `research-script-tooling-usage`) на коммите `825ba48` вынесли шесть
контрактных вопросов: три припаркованных в эпике 6 (`Contact.Email`/legacy-получатели, EF-only
`CampaignContact`, пары чтения `IContactRepository`) и три новых (`pageSize=0`, ветка 3
`AddTelegramOperator`, члены фейков без прямых тестовых вызовов).

Границы эпика: числовые значения enum, схема БД и OpenAPI baseline v1 неизменны (INV-2/INV-3);
сценарии и слои C-01…C-06 не трогаются; горячий путь `ProcessAsync` и SQL репозиториев неизменны
(INV-4). Принцип necessity-audit: «нет потребителей ≠ разрешение удалить». Два вопроса исследования
потребовали уточнения постановки по факту кода — они отмечены ниже.

## Решение

### 1. Contact.Email и legacy-поверхность /api/recipients — оставить

`/api/recipients` входит в OpenAPI baseline v1; INV-2 запрещает дифф, поэтому удаление в эпике 6
невозможно. ADR 0002 сохраняет маршрут для совместимости с email-клиентами; NFR-8 (внешних
потребителей API нет) снимает обязанность deprecation-периода, но не отменяет baseline.
`Contact.Email` — `[NotMapped]` свойство совместимости (`src/PackCall.Core/Entities/Contact.cs:21`);
единственный production-читатель — `ResponseMapping.ToResponse` для `RecipientResponse`
(`src/PackCall.Api/Models/ResponseMapping.cs:19`). Пока жив маршрут — жив `Email`.

Удаление/эволюция legacy-поверхности — отдельное контрактное решение после 0.5 с регенерацией
baseline по AD-7, не сокращение. Тикетов в эпике 6 не создаёт.

### 2. EF-only CampaignContact — оставить

Класс не мёртв: EF-модель маппит таблицу снимка `campaign_contacts`
(`src/PackCall.Infrastructure/AppDbContext.cs:62-67`) и строит на ней составной внешний ключ
`Delivery(campaignId, contactId) → campaign_contacts` (`src/PackCall.Infrastructure/AppDbContext.cs:84`).
Это DB-целостность «доставка существует только для контакта из снимка» (ADR 0001, инварианты 1/5).
Строки пишутся и читаются raw SQL (`CampaignRepository.CreateWithSnapshotAsync`,
`DeliveryRepository.FormDeliveriesFromSnapshotAsync`) намеренно, ради bulk-производительности; отсутствие
прямых инстанцирований в src — не признак мёртвости. CLR-тип нужен модели, миграциям и FK доставки.
Удаление сломает EF-модель и целостность снимка; INV-3 также запрещает менять схему. Тикетов не создаёт.

### 3. Пары чтения IContactRepository — оставить обе

`GetContactAsync`/`GetContactsAsync` читают все контакты (потребитель `ContactsController`);
`GetAsync`/`GetPageAsync` — только контакты с email-каналом (потребитель `CampaignService` →
`RecipientsController`), фильтр `EmailContacts` (`src/PackCall.Infrastructure/Repositories/ContactRepository.cs:109-110`).
Разная семантика и разные потребители — это не дубли. Объединение смешает all-contacts поверхность с
email-only legacy-фильтром, выигрыша не даёт, а INV-4 требует сохранять SQL репозиториев. Делегирование
`GetContactAsync → GetAsync` в фейке — вопрос fidelity (вопрос 6), не основание объединять production-пары.
Тикетов не создаёт.

### 4. pageSize=0 — контракт уже корректен (400); деление в ResponseMapping латентно

**Уточнение постановки исследования.** Через HTTP `pageSize=0` не даёт `DivideByZeroException`: все четыре
пагинированных маршрута отвергают `pageSize<1` → 400. У `/api/campaigns`, `/api/campaigns/{id}/deliveries`,
`/api/recipients` это сервисный guard `ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1)`
(`src/PackCall.Core/Services/CampaignService.cs:236-237,244-245,252-253`) → ветка `ArgumentException`
обработчика (`src/PackCall.Api/Middleware/ApiExceptionHandler.cs:19`); у `/api/contacts` — `[Range(1,100)]`
(`src/PackCall.Api/Controllers/ContactsController.cs:36`). Деление `TotalCount / pageSize` без защиты
(`src/PackCall.Api/Models/ResponseMapping.cs:32`) — латентный `DivideByZeroException`, недостижимый через
HTTP, поскольку все вызывающие гарантируют `pageSize ≥ 1`. Формулировка исследования «pageSize=0 →
DivideByZeroException» описывает функцию в изоляции, а не наблюдаемое HTTP-поведение.

Контракт AD-7 (`pageSize ≥ 1`, иначе 400) не меняется, OpenAPI не трогаем. Реальный пробел: поведение
`pageSize=0 → 400` на трёх сервисных маршрутах не закреплено тестом. Решение: оставить контракт;
рекомендовать regression-тест `pageSize=0`/`pageNumber=0 → 400` на трёх маршрутах (маленькая
hardening-история, не сокращение). Guard в `ResponseMapping` — опциональная defense-in-depth, не требуется.

### 5. Ветка 3 AddTelegramOperator — намеренно, не дефект

**Уточнение постановки исследования.** Это host-separation (ADR 0005): API и Worker — отдельные процессы.
Ветка 3 (`src/PackCall.Infrastructure/ServiceCollectionExtensions.cs:65-68`) в API-хосте (live-режим:
`LiveChatId` задан, `Endpoint=null`, проверенный endpoint отсутствует) регистрирует доступность
`telegramLiveConfigured: true` без отправителя, чтобы гейт запуска `HasOperator(Telegram)=true`
(`src/PackCall.Core/Services/CampaignService.cs:126`) пропускал старт telegram-кампании; сам отправитель
живёт в Worker. В Worker ветка 3 недостижима: `ValidateLiveEndpointAsync`
(`src/PackCall.Infrastructure/Hosting/TelegramOperatorSettings.cs:56-67`) при заданном `LiveChatId` либо
возвращает проверенный endpoint → ветка 1, либо бросает `PackCallConfigurationException` и Worker не
стартует (`src/PackCall.Worker/Program.cs:18-19,30-34`). `ChannelOperatorUnavailableException` в
`ProcessAsync` (`src/PackCall.Core/Services/DeliveryProcessingService.cs:131-132`) — предохранитель
Worker, не срабатывающий в корректно настроенном Worker; API `ProcessAsync` не вызывает.

Оставить: удаление ветки 3 заблокирует старт telegram-кампаний через API (`HasOperator=false → 409`).
Опционально — поясняющий комментарий о намерении. Операционный риск вне сокращения: `HasOperator` в API —
конфиг-утверждение, а не live-health; если Worker не может отправлять, кампания стартует, но доставки стоят.
Тикетов не создаёт.

### 6. Фейки — удалить CreateCount; остальные четыре интерфейсные; fidelity не выравнивать

`FakeCampaignRepository.CreateCount` (`tests/PackCall.Test/Support/Fakes.cs:25`) — не интерфейсный член,
нулевое читателей во всём репозитории (определение :25 и инкремент :70). Единственный действительно мёртвый
→ удалить (сокращение, SM-5/SM-C3). Соседний `UpdateCount` (:26) читается
(`tests/PackCall.Test/Unit/Campaigns/CampaignWorkflowTests.cs:113,116`) — оставить.

`GetContactAsync`/`GetContactsAsync`/`ReplaceAddressesAsync` (`FakeContactRepository : IContactRepository`)
и `GetPage` (`FakeDeliveryRepository : IDeliveryRepository`) обязательны интерфейсом, который потребляет
production (`ContactsController`; `CampaignService.GetDeliveriesAsync`). Нулевые прямые тестовые вызовы ≠
разрешение удалить: удаление требует сжатия интерфейса, то есть удаления production-поверхности (вопрос 1,
защищено INV-2). Оставить.

Расхождения fidelity (делегирование `GetContactAsync → GetAsync` без email-фильтра, пагинация без
валидации/клампа, in-memory без блокировок, `DateTime.UtcNow` против `clock_timestamp()`, мутация общих
объектов против `AsNoTracking`) — намеренное упрощение in-memory фейков для быстрых unit-тестов логики.
Полную fidelity закрывают интеграционные тесты с настоящим репозиторием на PostgreSQL; выравнивать
in-memory до PG-семантики — over-engineering. Оставить. Делегирование безвредно (нулевые вызовы);
поправка для точности опциональна и малоценна.

## Рассмотренные альтернативы

- **Удалить /api/recipients и Contact.Email сейчас** — отклонено: INV-2 (OpenAPI baseline) и ADR 0002
  защищают маршрут; эволюция — отдельное решение после 0.5.
- **Удалить CampaignContact как «EF-only»** — отклонено: несущий для EF-модели, миграций и FK доставки.
- **Объединить пары чтения IContactRepository** — отклонено: разная семантика/потребители, INV-4.
- **Починить деление в ResponseMapping как «баг pageSize=0»** — отклонено как контрактная правка: поведение
  уже 400; допустим лишь опциональный guard и regression-тест.
- **Убрать ветку 3 AddTelegramOperator как «дефект»** — отклонено: намеренный host-separation, удаление
  ломает старт telegram-кампаний через API.
- **Удалить все 5 членов фейков без прямых вызовов / выровнять fidelity** — отклонено: 4 члена интерфейсные;
  fidelity — роль интеграционных тестов. Удаляется только `CreateCount`.

## Последствия

- Единственное новое сокращение: удалить `FakeCampaignRepository.CreateCount` (определение и инкремент).
- Рекомендуемая hardening-история (не сокращение): regression-тест `pageSize=0`/`pageNumber=0 → 400` на
  `/api/campaigns`, `/api/campaigns/{id}/deliveries`, `/api/recipients` — закрепляет сервисный guard.
- Остальные четыре вопроса закрыты Decision «оставить»; тикетов не требуют.
- Постановки вопросов 4 и 5 в исследованиях уточнены: латентный дефект вместо наблюдаемого и намеренное
  поведение вместо дефекта. Документы исследований не переписываются — уточнение зафиксировано здесь.

## Трассировка

Эпик `epic-core-reduction` (Parked и Notes); ADR 0001 (снимок, инварианты), ADR 0002 (AD-7, NFR-8,
`/api/recipients`), ADR 0005 (host-separation). Исследования: `research-core-type-usage`,
`research-infrastructure-usage` (§3), `research-api-worker-surface` (§1), `research-test-support-usage`
(§4–5) на коммите `825ba48`.
