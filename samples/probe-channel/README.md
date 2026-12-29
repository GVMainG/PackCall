# Пробный канал probe-demo — образец подключения

Образцы для проверки расширяемости (E08-REQ-25, E09-REQ-38): третий канал `probe-demo` и два
оператора `ProbeAlpha`/`ProbeBeta` подключаются **только новыми файлами**. Файлы из
`samples/` не входят ни в один csproj и не компилируются в продукт; контракт продукта
(`GET /api/channels` = email+telegram, OpenAPI) не меняется. Реальной отправки нет:
отправители подтверждают приём в процессе и разрешены только в окружении `test`.
Проверка выполняется в отдельной чистой копии; после неё пробные файлы и правки точных
ожиданий убираются из продукта. Итоговая версия эпика 98
`bd62e25387c90ec386f180a4f21b289408eaafbc` содержит только штатные каналы `email` и
`telegram`; стоимость пробы 9.16 и итоговые проверки —
[evidence эпика 98](../../docs/evidence/epic98/README.md).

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

Новый канал реализует `IChannel` (`Name`, `NormalizeAddress`, `ValidateMessage`) в сборке Core;
реестр сам находит конкретные стратегии с конструктором без параметров и проверяет границы
имени и результата нормализации. Новый оператор реализует `IOperatorModule` в сборке Operators:
`Key` — пара `OperatorKey(channel, name)`, `SupportedEnvironments` ограничивает окружения,
`DescribeRoute(configuration, environment)` читает только свой срез настроек и сообщает
`RequiresIsolation`, а `RegisterWorkerAsync(services, configuration, ct)` регистрирует keyed
`IMessageSender` под этой парой. Для общей квоты используйте Core-контракт `ISendQuotaStore`;
для подготовки перед отправкой можно опубликовать keyed `IWorkerOperatorInitializer`.
Ожидаемые ошибки отправки наследуйте от Core-типа `SendException`, если они должны попадать
в измерения. Готовность маршрута можно объявить keyed-маркером `IOperatorReadiness`.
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
   таблице выше. `git status` должен показывать только новые файлы и обновление двух
   файлов точных проверок из раздела «Стоимость расширения» выше; правок существующих классов приложения быть
   не должно.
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

5. После проверки удалите пробные файлы из продуктовых каталогов и верните ожидания
   `["email","telegram"]` в двух файлах точных проверок. В продуктовую сборку образец не
   возвращается; штатный набор каналов проверяется полным `postgres_tests.py`.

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

Стоимость пробы 9.16 (diff `0163630..a747c79`) — 7 файлов,
+571/−3 строки в git: 4 новых файла продукта (+62 чистых строки C#) и 3 файла .NET-тестов
(+439/−3 чистых строки; один новый тест и два файла точных проверок списка каналов).
Существующие классы приложения не менялись. После удаления пробы из итоговой версии её
вклад в объём продукта равен нулю; чистые строки считаются без пустых строк и комментариев.
Методика, итоговая стоимость архитектуры и числа — в
[evidence эпика 98](../../docs/evidence/epic98/README.md); историческая стоимость подключения
канала 8.6 — в [evidence эпика 84](../../docs/evidence/epic84/extension-and-throughput.md).
