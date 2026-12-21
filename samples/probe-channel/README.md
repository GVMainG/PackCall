# Пробный канал probe-demo — образец подключения

Образцы для проверки расширяемости эпика 84 (E08-REQ-25): третий канал `probe-demo` и два
оператора `ProbeAlpha`/`ProbeBeta` подключаются **только новыми файлами**. Файлы из
`samples/` не входят ни в один csproj и не компилируются в продукт; контракт продукта
(`GET /api/channels` = email+telegram, OpenAPI) не меняется. Реальной отправки нет:
отправители подтверждают приём в процессе и разрешены только в окружении `test`.

Имя `probe-demo` выбрано уникальным: тестовый хук `ChannelRegistry.Register` в
`ChannelRegistryTests`/`WorkerRoutePostgresTests`/`ChannelRegistryApiPostgresTests`
регистрирует тестовый канал `probe`, и совпадение имён дало бы дубль при сканировании Core.

## Состав

| Файл образца | Куда копируется | Назначение |
| --- | --- | --- |
| `src/PackCall.Core/Channels/ProbeChannel.cs` | `src/PackCall.Core/Channels/` | Стратегия канала `probe-demo`: нормализация адреса (trim, нижний регистр, без пробелов), без лимита текста. Обнаруживается `ChannelRegistry` сканированием сборки Core. |
| `src/PackCall.Operators/ProbeDemo/ProbeSender.cs` | `src/PackCall.Operators/ProbeDemo/` | Тестовый отправитель: мгновенное подтверждение `SendResult.Success()`. |
| `src/PackCall.Operators/ProbeDemo/ProbeAlpha/ProbeAlphaModule.cs` | `src/PackCall.Operators/ProbeDemo/ProbeAlpha/` | Модуль оператора `probe-demo/ProbeAlpha`: `DescribeRoute` читает свой срез `Operators:probe-demo:ProbeAlpha:Enabled`, `RegisterWorkerAsync` регистрирует keyed `IMessageSender` под `OperatorKey` только у Worker. |
| `src/PackCall.Operators/ProbeDemo/ProbeBeta/ProbeBetaModule.cs` | `src/PackCall.Operators/ProbeDemo/ProbeBeta/` | Модуль оператора `probe-demo/ProbeBeta` с независимым срезом `Operators:probe-demo:ProbeBeta:Enabled` и собственным `RegisterWorkerAsync`. |
| `config/probe-operators.json` | фрагмент appsettings или переменные окружения | Включение обоих модулей. |
| `tests/PackCall.Test/Integration/Probe/ProbeChannelPostgresTests.cs` | `tests/PackCall.Test/Integration/Probe/` | Проба: обнаружение канала/операторов, две кампании с явным выбором, эквиваленты SM-2 и SM-6. |

Существующие классы регистрации, точки входа `Api/Program.cs` и `Worker/Program.cs`,
списки модулей и API править не нужно: канал находится сканированием Core, модули —
сканированием сборки Operators, ключи — пара `(Channel, Name)` в Keyed DI. API вызывает
`AddOperatorCatalog` и публикует только каталог пар без отправителей; зависимости включённых
модулей подключает Worker через `AddWorkerOperatorsAsync` и `RegisterWorkerAsync`.
Модулю с асинхронной подготовкой доступен необязательный keyed singleton
`IWorkerOperatorInitializer` по ключу пары: Worker вызывает `PrepareAsync` после `SchemaGate`
и до первого захвата, затем требует ровно один разрешаемый `IMessageSender` по паре.
Модулям без подготовки, как в образце, инициализатор не нужен.

## Стоимость расширения: точные контрактные проверки списка каналов

Добавление канала в Core меняет `ChannelRegistry.Names`, поэтому **точные проверки списка
каналов в существующих тестах требуют обновления** — это стоимость расширения
(E08-REQ-28), а не правка продуктовых классов. На копии с подключёнными образцами без
обновления этих проверок падают ровно три теста:

- `ChannelRegistryTests.DiscoversCoreStrategiesAndResolvesExactNames` — ожидает `["email","telegram"]`;
- `ChannelRegistryTests.RegisterRejectsExistingNameWithoutChangingRegistry` — ожидает `["email","telegram"]`;
- `ChannelsApiPostgresTests.ListsSupportedChannelsInBothSenderModes` — ожидает `["email","telegram"]` от `GET /api/channels`.

Обновление — добавить `probe-demo` в ожидаемые списки (или сверять с `ChannelRegistry.Names`).
Коллизии `ChannelRegistry.Register` при уникальном имени нет: тесты с хуком
(`RegisterAddsProbeAndDisposeRemovesIt`, `StaleRegistrationDoesNotRemoveReRegisteredChannel`,
`WorkerRoutePostgresTests`, `ChannelRegistryApiPostgresTests`) проходят. Продуктовые
классы, регистрация и точки входа не меняются; в продукте без образцов контракт
`GET /api/channels` = email+telegram сохраняется.

## Подключение на свежей копии

1. Создайте свежую копию (worktree) нужного коммита и скопируйте файлы образцов по
   таблице выше. `git status` должен показывать только новые файлы.
2. Включите модули одним из способов:
   - переменные окружения API и Worker:
     `Operators__probe-demo__ProbeAlpha__Enabled=true`,
     `Operators__probe-demo__ProbeBeta__Enabled=true`;
   - фрагмент `config/probe-operators.json` в appsettings (например,
     `appsettings.Probe.json` + `DOTNET_ENVIRONMENT=Probe`);
   - в тестах — `AddInMemoryCollection` с теми же ключами.
   Окружение обязательно `PACKCALL_ENVIRONMENT=test`; в `prod` включённый пробный
   модуль останавливает запуск (`SupportedEnvironments=[test]`).
   Канонический путь настроек нового модуля — `Operators:<канал>:<оператор>`. Короткие
   секции `Operators:EmailMockAgnostic`, `Operators:EmailMockAgnosticHttp` и
   `Operators:telegram-bot` — псевдонимы только соответствующих встроенных пар; образец их
   не наследует. Каждый оператор читает только свой срез, поэтому одинаковые имена на разных
   каналах не пересекаются.
3. Пересоберите продукт (обнаружение классов требует пересборки):
   `dotnet build PackCall.slnx -c Release` либо сборка в Docker `sdk:10.0`, как в
   `scripts/performance/postgres_tests.py`.
4. Прогоните тесты пробы (нужен PostgreSQL, переменная `PACKCALL_TEST_POSTGRES`;
   изолированный запуск — по образцу `postgres_tests.py` с фильтром):

   ```powershell
   dotnet test tests/PackCall.Test --filter "FullyQualifiedName~ProbeChannelPostgresTests"
   ```

## Путь контакт → две кампании → подтверждение каждым оператором

При двух включённых модулях черновик без явного выбора отклоняется (неоднозначность
маршрута), поэтому кампании передают `operators` явно:

```http
POST /api/contacts
{ "channels": [ { "channel": "probe-demo", "address": "alpha-1" } ] }

POST /api/campaigns
{ "name": "Probe A", "messageText": "text", "selection": "all",
  "channels": ["probe-demo"], "operators": [ { "channel": "probe-demo", "name": "ProbeAlpha" } ] }

POST /api/campaigns
{ "name": "Probe B", "messageText": "text", "selection": "all",
  "channels": ["probe-demo"], "operators": [ { "channel": "probe-demo", "name": "ProbeBeta" } ] }

POST /api/campaigns/{id}/start
```

Worker захватывает доставки по закреплённой паре и подтверждает каждой парой свой
отправитель; маршрут фиксируется в `campaign_channels.operator` и не подменяется.
Тест `TwoCampaigns_ExplicitOperators_EachConfirmsItsDeliveries` проходит этот путь
целиком и сверяет журнал: одна терминальная запись `InProgress → Sent` на доставку.

## Гарантии на пробном канале

- SM-2 (`SnapshotSurvivesAddressPatch_NoExtraOrRepeatCalls`): контакты без
  probe-demo-адреса не дают доставок; PATCH адреса после формирования не меняет снимок;
  вызовов ровно по числу доставок, без повторов и лишних.
- SM-6 (`WorkerStopAndExpiredLease_RecoverWithoutFalseTerminal`,
  `LateResultAfterRecapture_IsNotApplied`): остановка Worker и устаревший результат
  не создают ложных Sent/Failed; после истечения закрепления доставка возвращается
  и кампания завершается без ручной правки БД.

## Стоимость подключения

Стоимость пробы — diff свежей копии до/после: только новые файлы из таблицы, плюс
раскрытое выше обновление точных контрактных проверок списка каналов. Чистые строки
считаются без пустых строк и комментариев; методика и числа — в отчёте
`docs/evidence/epic84/`.
