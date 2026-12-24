# Эпик 98 — независимая ревизия качества (9.18)

- **Дата:** 2026-12-24
- **Трассировка:** E09-REQ-44, E09-REQ-45, E09-REQ-46, E09-REQ-47, E09-REQ-48; INV-1…INV-5
- **План:** `_bmad-output/initiative-packcall/tickets/epic-independent-operators/tickets/story-quality-review-plan.md`
- **Диапазон ревизии:** `b1e5ce648da167ddacae8154f942d6bbfd0267a7..399c05712ff18e95f09daf2367cd987ae0cc18d2` (19 коммитов, 179 файлов).
- **Метод:** независимое чтение фактического `git diff -M b1e5ce6..HEAD` и текущего кода `src/`, `tests/`, стенда; планы исполнителя 9.1–9.17 использованы только как контекст, не как доказательство. Сырые артефакты ревизии — вне Git, в `artifacts/epic98-review/`.

## 1. Итог

Реализация эпика 98 подтверждена по всем 17 историям и 43 требованиям. **Подтверждённых дефектов не найдено**, поэтому продуктовые правки и регрессионные проверки не потребовались (E09-REQ-45/46 — ветка «дефект не подтверждён»). **Доказанно безопасных сокращений `src` не найдено**; два кандидата отклонены с причинами (раздел 5). Поведение и контракты сохранены: миграций в diff нет, OpenAPI изменён только в описании 400 PATCH, HTTP-маршруты и схема БД не менялись. Полный набор локальных проверок README пройден на итоговом продуктовом HEAD без пропусков (раздел 6).

Ревизия не является повторной сертификацией 1M/ч (#27): замер 50 000 доставок исторический, принят из evidence 9.17 и не перепроверялся прогоном; пересчитана только стоимость по методике `cost-summary.json`.

## 2. Вердикты по историям 9.1–9.17

| История | Коммиты | Требования | Вердикт |
| --- | --- | --- | --- |
| 9.1 Общая квота отправки | `deb20f6` | REQ-01…03 | подтверждено |
| 9.2 Контракты хостов | `f4b4ba2`, `1c72816` | REQ-04…06 | подтверждено |
| 9.3 Сборка Operators | `a0de14f` | REQ-07…09 | подтверждено |
| 9.4 Перенос эмуляторов | `920db0c` | REQ-10, 11 | подтверждено |
| 9.5 Маркер окружения БД | `a169ae3` | REQ-12, 13 | подтверждено |
| 9.6 Каталог только в API | `8089d44` | REQ-14, 15 | подтверждено |
| 9.7 Изоляция настроек | `c4c942e` | REQ-16…18 | подтверждено |
| 9.8 Готовность отправителей | `a893bdd` | REQ-19, 20 | подтверждено |
| 9.9 Матрица запуска Compose | `eba7699` | REQ-21…23 | подтверждено |
| 9.10 Имена каналов и адреса | `21fc5a4` | REQ-24…26 | подтверждено |
| 9.11 Правила текста канала | `ed14ed2` | REQ-27, 28 | подтверждено |
| 9.12 Защита PATCH черновика | `5bbe023` | REQ-29, 30 | подтверждено |
| 9.13 Владение legacy-маршрутом | `be1c20c` | REQ-31, 32 | подтверждено |
| 9.14 Захват по парам | `531a48a` | REQ-33, 34 | подтверждено |
| 9.15 Планирование циклов | `0163630` | REQ-35…37 | подтверждено |
| 9.16 Проба двух операторов | `a747c79`, `bd62e25` | REQ-38…40 | подтверждено |
| 9.17 Приёмка и стоимость | `399c057` | REQ-41…43 | подтверждено |

## 3. Вердикты по требованиям E09-REQ-01…43

Доказательства — чтение текущего кода (file:line) и набор тестов; команды проверок — раздел 6.

| REQ | Вердикт | Доказательство |
| --- | --- | --- |
| 01 | подтверждено | `TelegramBotModule.QuotaPolicy` (`src/PackCall.Operators/Telegram/TelegramBot/TelegramBotModule.cs:30`): ключ 0 при `Endpoint` (test), иначе `liveBot.BotId` из `getMe`; интервал 33,5 мс. `TelegramQuota.cs:6` делегирует оба вызова. Тесты `TelegramQuotaTests.TestModuleUsesQuotaKeyZero…`, `ProdWorkerPreparationCallsGetMeOnce…`, `TelegramQuotaPostgresTests.ConcurrentSendersShareOneBot…` |
| 02 | подтверждено | `PostgresSendQuotaStore.WaitForPermitAsync` (`src/PackCall.Infrastructure/Sending/PostgresSendQuotaStore.cs:10`): атомарный слот `ON CONFLICT … WHERE next_request_at <= clock_timestamp()`, отдельный контекст на вызов, без транзакции на HTTP; отмена отличается от ошибки хранилища. `TelegramQuotaPostgresTests.PermitWaitsForSharedPause…`, `CallerCancellationIsNotWrapped…` |
| 03 | подтверждено | `TelegramSender.cs:44`: при `SendQuotaStoreException`/отмене записи паузы журналируется безопасная причина и возвращается исходный `RetryAfter`; без зависимости от `NpgsqlException`. `TelegramOperatorHttpTests` (pauseFails), `TelegramQuotaPostgresTests.DatabaseFailureBecomesCoreStoreError…` |
| 04 | подтверждено | `PackCallConfiguration.ParseEnvironment` (`src/PackCall.Infrastructure/Hosting/PackCallConfiguration.cs:9`) до DI; типизированный `PackCallEnvironment` передаётся в `AddSchemaGate`/модули. `EnvironmentGuardTests`, `HostEnvironmentStartupTests.MissingEnvironment…/Misspelled…/RemovedTelegramSendMode…` |
| 05 | подтверждено | `OperatorModules.Publish` (`src/PackCall.Operators/OperatorModules.cs:91`): профиль HTTP приоритетнее, иначе первый, иначе Default; `MeasurementHost.cs:29` берёт `OperatorMeasurementProfile` из DI, не `TestOperatorSettings`. `MeasurementOperatorSettingsTests.HttpProfileWins…`, `ReportUsesModuleProfileWithoutKeyedTestOperatorSettings` |
| 06 | подтверждено | `SendException` в Core (`src/PackCall.Core/Sending/SendException.cs`); `DeliveryWorker.cs:263` ловит `SendException`, не `TestOperatorException`. `DeliveryWorkerTests.Worker_ContinuesCapturedBatchAfterCoreOnlySendException` |
| 07 | подтверждено | Граф ссылок: Api/Worker→Core+Operators+Infrastructure; Operators/Infrastructure→только Core; Migrator→Infrastructure. `OperatorAssemblyBoundaryTests.ProductProjectsHaveOnlyTheDeclaredDirectReferences`, `OperatorsReferencesOnlyAllowedPackagesAndNoInfrastructure` (пакеты Operators — только Configuration/DI/Logging Abstractions, без EF Core/Npgsql) |
| 08 | подтверждено | Публикация Migrator: только `PackCall.Core.dll`, `PackCall.Infrastructure.dll`, `PackCall.Migrator.dll`; `PackCall.Operators.dll` отсутствует. `HostEnvironmentStartupTests.MigratorOutputAndDepsDoNotContainOperators` |
| 09 | подтверждено | Каталог обнаруживает встроенные реализации только в сборке Operators: `OperatorModules.Discover()` (`src/PackCall.Operators/OperatorModules.cs:109`) сканирует `typeof(OperatorModules).Assembly`. Ключи `email/EmailMockAgnostic`, `email/EmailMockAgnosticHttp`, `telegram/telegram-bot` сохранены в модулях; `OperatorHttpTransport` перенесён без изменения логики (R098): предел ответа, таймаут тела, внешняя отмена, `AllowAutoRedirect=false`. `OperatorModuleTests.BuiltInDiscoveryReadsOnlyOperatorsAssemblyAndIncludesAllBuiltIns`, `DiscoveryIgnoresModuleInConsumerTestAssembly`, `OperatorHttpTests`, `OperatorContractTests` |
| 10 | подтверждено | Эмуляторы в `tests/Emulators/{Email,Telegram}` (R100, 0 чистых строк); DNS/порты/`/healthz`/маршруты сохранены; ссылки стендов обновлены (`session.py`, `run.py`, `operator_contract.py`, `privacy.py`, coordination `compose.yml`). `test_compose_profiles.py`, mixed probe/unittest |
| 11 | подтверждено | `session.py:99`: контекст эмулятора `tests/Emulators/Email`, fallback на `src/PackCall.TestEmailOperator` для базового снимка; `run.py.source_sha256` включает эмулятор. `test_baseline.py` (снимки old/new/both/missing) |
| 12 | подтверждено | `MigratorArguments.ConfirmEnvironment` (`src/PackCall.Migrator/MigratorArguments.cs:11`) читает только `--confirm-environment=<value>` из аргументов; повтор/иная форма → null. `EnvironmentMarker.BindAsync`: свежая БД автоматически, существующая без маркера — только с совпадающим подтверждением. `MigratorArgumentsTests`, `EnvironmentMarkerTests.ExistingWithoutMarker…`, `HostEnvironmentStartupTests.ExistingDatabaseWithoutMarker_RejectsSavedConfiguration…` |
| 13 | подтверждено | `EnvironmentMarker.BindAsync`: advisory-блокировка `pg_try_advisory_lock(hashtext('packcall_environment'), hashtext(current_schema()))`, повторная проверка маркера в транзакции; `ReadAsync` отклоняет несколько строк; `SchemaGate.cs:27` читает маркер до ожидания схемы. `EnvironmentMarkerTests.ConcurrentBindings…/AmbiguousMarker…/ForeignMarker…`, `HostEnvironmentStartupTests.ConcurrentMigrators…` |
| 14 | подтверждено | `OperatorModules.DescribeAll` (`src/PackCall.Operators/OperatorModules.cs:50`): сортировка Ordinal, лимиты 32/64 скаляров, запрет пробелов/U+0000, неизвестный канал, дубль пары (включая выключенные) до регистрации. `OperatorCatalogRoleTests.DuplicateKeysIncludingDisabled…/InvalidOperatorNames…/OperatorNameOf64…/OperatorNameOf65…` |
| 15 | подтверждено | `AddOperatorCatalog` только каталог; `RegisterWorkerAsync` вызывается лишь в `AddWorkerOperatorsAsync`. `Api/Program.cs:26` без отправителей. `OperatorCatalogRoleTests.CountingModuleFactoriesAndClientsAreCreatedOnlyByWorker`, `CatalogOnlyApiPostgresTests` |
| 16 | подтверждено | `OperatorConfiguration.Validate` (`src/PackCall.Operators/OperatorConfiguration.cs:57`): коллизии канонических путей без учёта регистра, конфликт длинной/короткой секций по листьям без раскрытия значений. `OperatorSettingsIsolationTests.CanonicalPathCaseCollision…/LongAndShortSectionConflict…/SectionConflictNeverLeaksValueMarker` |
| 17 | подтверждено | `TestOperatorSettings.LegacySenderMode` (`src/PackCall.Operators/Email/TestOperatorSettings.cs:27`): опечатка режима и любой `TEST_SENDER_MODE` в prod останавливают запуск; `EnabledFlag` отклоняет неверный bool; приоритет секции над `TEST_*`, валидация URL/таймаута сохранена. `OperatorSettingsIsolationTests.LegacyModeTypo…/ProdRejectsAnyLegacyMode…/InvalidEnabledFlag…`, `OperatorModuleTests.HttpSliceReusesLegacyValidationRules` |
| 18 | подтверждено | Общий страж `SupportedEnvironments` в `OperatorModules.DescribeAll` (`src/PackCall.Operators/OperatorModules.cs:83`): включённый модуль вне своего окружения останавливает запуск — тестовые Email в prod запрещены. `TelegramOperatorSettings.Parse` (`src/PackCall.Operators/Telegram/TelegramBot/TelegramOperatorSettings.cs:21`): test запрещает токен (`TelegramFakeTokenForbidden`) и внешний адрес, путь `botpackcall-fake`; prod — официальный API и один чат; выключенный модуль не читает токен. `OperatorModuleTests.ProdRejectsEnabledTestEmailModuleNamingKey`, `OperatorSettingsIsolationTests.ProdRejectsCanonicalOrAliasEnabledEmailOnBothHosts`, `OperatorCatalogRoleTests.ProdRejectsEnabledTestEmailAndTransitionalModeOnBothHostsBeforeRegistration`, `OperatorSettingsIsolationTests.TelegramTestGuard…/DisabledTelegramDoesNotReadToken…` |
| 19 | подтверждено | `SchemaGate` до `WorkerReadinessGate` (порядок hosted-служб, `ServicesStartConcurrently=false`); чужой маркер отказывает до `PrepareAsync`/`getMe`. `WorkerReadinessPostgresTests.ForeignMarkerStopsBeforeTelegramInitializers…`, `SuccessfulGetMeOrdersReadinessThenCapture…` |
| 20 | подтверждено | `WorkerReadinessGate.cs:13`: своя область DI на пару, необязательный keyed `IWorkerOperatorInitializer.PrepareAsync`, ровно один ненулевой `IMessageSender`; `Worker/Program.cs:12` `ValidateScopes=true`. `WorkerReadinessGateTests.MissingOrForeignKey…/DuplicateSender…/SingletonCapturingScopedDependency…/DisabledModuleRegistersAndInitializesNothing…` |
| 21 | подтверждено | `docker-compose.test.yml`/`test-http.yml`/`test-telegram.yml` передают canonical-секции обоим хостам без `TEST_SENDER_MODE`; `docker-compose.dcproj` — env `test-http.env`, проект `packcall-test-vs`, порядок `test→test-http→test-telegram`. `test_compose_profiles.py.ComposeProjectFiles`, `PreflightTestMatrix` |
| 22 | подтверждено | test-сеть `default.internal=true`, Worker/эмуляторы без edge, Api на edge+loopback; prod не internal, отдельные тома; остановка эмулятора не переключает транспорт (запрет внешнего URL в test). `test_compose_profiles.py.test_email_emulator_health_dependency_and_networks`, `egress_isolation.py` |
| 23 | подтверждено | `docker-compose.prod.yml` по умолчанию без операторов/реквизитов; `docker-compose.prod-telegram.yml` — токен только Worker, chat ID Api/Worker, обязательная интерполяция. `test_compose_profiles.py.test_prod_disabled_profile…/test_prod_enabled_overlay_and_secret_boundaries` |
| 24 | подтверждено | `ChannelRegistry.Add` (`src/PackCall.Core/Channels/ChannelRegistry.cs:53`) через `ChannelStorageText.IsValid(name, 32)`: пустое/пробельное/U+0000/некорректный UTF-16/дубль отклоняются, 32 допустимо, 33 нет. `ChannelRegistryTests.RegisterRejectsInvalidName…/RegisterCountsUnicodeScalars/RegisterRejectsMalformedUtf16…` |
| 25 | подтверждено | `ContactChannel.Create` (`src/PackCall.Core/Entities/ContactChannel.cs:19`): нормализация + `IsValid(normalized, 255)`; `Contact.ReplaceAddresses` проверяет набор целиком до записи; атомарная замена в транзакции. `ContactTests`, `ContactPostgresTests`, `ContactsApiPostgresTests` |
| 26 | подтверждено | `CampaignService.GetRecipientAsync/GetRecipientsAsync` (`src/PackCall.Core/Services/CampaignService.cs:287,316`) передают `ContactChannel.Email`; `ContactRepository.ReadContacts` фильтрует по каналу. `ContactsApiPostgresTests`, `PaginationContractPostgresTests` |
| 27 | подтверждено | `CampaignService.ValidateMessage` (`src/PackCall.Core/Services/CampaignService.cs:116`) в POST, снимке и PATCH по сохранённым каналам через `IChannel.ValidateMessage`; Telegram 4096 включительно, Email без лимита, пустой текст запрещён. `CampaignEditApiPostgresTests.PatchTelegramTextChecksLimit…/PatchEmailAcceptsLongText…`, `ChannelRegistryTests.MessageRulesArePerChannel` |
| 28 | подтверждено | `CampaignsController.cs:73`: `CampaignMessageValidationException` → `errors.messageText` до `catch (ArgumentException)` → `errors.operators`; PATCH использует `ParamName`. Переименование не перепроверяет текст (`Campaign.UpdateDetails:46`). `CampaignEditApiPostgresTests.PatchNameOnlyKeepsLegacyText…/PostAndPatchCheckStandaloneChannelFormat` |
| 29 | подтверждено | `CampaignRepository.TryUpdateDraftDetailsAsync` (`src/PackCall.Infrastructure/Repositories/CampaignRepository.cs:91`): `ExecuteUpdate` с фильтром `Status==Draft`; проигрыш → `DomainException` → 409. `CampaignEditApiPostgresTests.PatchPausedCampaignReturnsConflict…`, `CampaignStartRollbackPostgresTests` |
| 30 | подтверждено | `CampaignRepository.TryStartAsync` (`src/PackCall.Infrastructure/Repositories/CampaignRepository.cs:116`): CAS статуса, закрепление только пустых ключей, backfill доставок — одна транзакция (собственная или savepoint внешней), откат при ошибке/отмене. `CampaignStartRollbackPostgresTests`, `CampaignRouteApiPostgresTests` |
| 31 | подтверждено | `DeliveryRepository.CaptureBatchAsync` (`src/PackCall.Infrastructure/Repositories/DeliveryRepository.cs:71`): legacy NULL только при `HasOperator` + `LegacyOwner` + `IsReady(owner)` + владелец в разрешённом наборе; ключи БД не переписываются. `WorkerRoutePostgresTests.LegacyNullIsCapturedOnlyByAllowedSetWithChannelKeyOwner`, `WorkerReadinessPostgresTests.LegacyEmailWaitsForOriginalOperator…` |
| 32 | подтверждено | Явный выбор сохраняется с создания: `CreateCampaignAsync` (`src/PackCall.Core/Services/CampaignService.cs:27`) → `ValidateSelection` (:89) проверяет пару и собирает `selectedOperators` → `CreateWithSnapshotAsync(..., selectedOperators)` (:36) закрепляет ключ при создании. При старте закреплённая пара вне включённых → `ChannelOperatorUnavailableException` → 409 без альтернативы (`StartCampaignAsync:199`); 0/1/2 включённых без выбора. `CampaignRouteApiPostgresTests` (путь создания и старта), `ChannelsApiPostgresTests.StartRejectsMissingOperatorBeforeWorkerCanCapture` |
| 33 | подтверждено | `DeliveryRepository.CaptureBatchAsync:85`: поэлементное сравнение пар через `unnest(pairChannels, pairNames)` (без коллизии склеивания), фильтр в `candidates` до `LIMIT`, пустой набор → `[]`. `WorkerRoutePostgresTests.SlashNamesDoNotCollide…/AllowedPairsFilterBeforeLimit…/EmptyAllowedSetCapturesNothing…` |
| 34 | подтверждено | `FOR UPDATE … SKIP LOCKED`, срок закрепления после блокировки пакета; статус/отсрочка/срок сохранены. `WorkerRoutePostgresTests.CaptureSkipsRowLockedByAnotherTransaction…/ParallelCapturesWithDisjointAllowedSets…/CancelledAllowedCapture…` |
| 35 | подтверждено | `DeliveryWorker.BuildLaneGroups` (`src/PackCall.Worker/Background/DeliveryWorker.cs:60`): Parallelism=1 — все готовые пары; >1 — общий набор сохраняет последний цикл, изолированные делятся по модулю; без общего — детерминированное распределение. `DeliveryWorkerTests.Worker_AllocatesReadyGroupsByIsolationProperty`, `WorkerRoutePostgresTests.WorkerSchedulesSharedAndIsolatedGroups…/ThreeChannels…` |
| 36 | подтверждено | `DeliveryWorker.RunLoopAsync:160`: локальный курсор, пустая группа сразу уступает следующей, `IdleDelay` только после полного пустого обхода; своя область DI на попытку, recovery отдельно. `DeliveryWorkerTests.Worker_RotatesGroupsAndSkipsEmptyGroupWithoutIdleDelay/Worker_WaitsIdleDelayOnlyAfterFullEmptyPass/Worker_UsesSeparateDiScopes…` |
| 37 | подтверждено | `DeliveryProcessingService.ProcessAsync` (`src/PackCall.Core/Services/DeliveryProcessingService.cs:88`): терминал только через `TryCompleteAsync` с владением и сроком; неизвестный исход/таймаут/отмена оставляют доставку восстановимой на прежней паре; поздний ответ → `StaleResult` без журнала/метрик. `WorkerRoutePostgresTests.RealWorkerLateResult…/RealWorkerUnknownTimeout…/RealWorkerRetryAfter…/LateResultAfterRecapture…`, SM-6 |
| 38 | подтверждено | Проба `a747c79`: 7 файлов (4 новых продукта + 3 теста), существующие классы приложения не менялись; образец только в `samples/probe-channel/`, не входит ни в один csproj; в штатной сборке `probe-demo` отсутствует. `git diff --name-status 0163630..a747c79`, `samples/probe-channel/README.md` |
| 39 | подтверждено | DB-уровень: `ProbeChannelPostgresTests.TwoCampaigns_ExplicitOperators_EachConfirmsItsDeliveries` (образец) — закреплённый оператор (`ReadPinnedOperatorAsync`), снимки адресов, одна терминальная запись на доставку (`AssertTerminal`), `ProbeSender` разрешается под своей парой. Уровень вызовов: `SnapshotSurvivesAddressPatch_NoExtraOrRepeatCalls` (`samples/probe-channel/tests/PackCall.Test/Integration/Probe/ProbeChannelPostgresTests.cs:193`) — различимость по ID доставки, `Address==AddressSnapshot`, `Assert.Empty(betaFake.Requests)` ловит подмену и лишние вызовы. После `bd62e25` проба удалена, вклад в продукт = 0 |
| 40 | подтверждено | SM-2 `CampaignAudiencePostgresTests.WorkerSendsOnlySelectedPairsUsingDraftAddresses` — Passed: одна доставка на выбранную пару с адресом, снимок сохраняется после PATCH, без вызовов вне выборки/повторов. TRX `artifacts/performance/ad476b8d-…/full.trx` |
| 41 | подтверждено | Полный набор локальных проверок без пропусков (раздел 6): 809/809 .NET, SM-2 Passed, SM-6 A/B/C PASS с `false_sent=0`/`false_failed=0`, mixed 5/5. Команды и числа зафиксированы |
| 42 | подтверждено | Evidence 9.17 §4: уникальные `Sent` в БД (50 000) сопоставлены с окном измерения для baseline и итога, разность приведена; заявки на 1M/ч нет. Числа исторические, приняты без повторного прогона (ограничение ревизии) |
| 43 | подтверждено | Пересчёт `artifacts/epic98/cost.py` на `bd62e25` совпадает с `cost-summary.json` до строки (175 файлов, +9181/−1235; `product_src` 71 файл, +1194/−514); на HEAD `399c057` `product_src` идентичен (+1194/−514), отличается только документация. Проба 9.16 посчитана отдельно (7 файлов, +571/−3 сырых, +501/−3 чистых). Раздел 4 |

## 4. Стоимость: пересчёт на HEAD ревизии

Методика `artifacts/epic98/cost.py` (чистые строки без пустых/комментариев, служебные файлы проектов исключены, переносы R100 дают 0).

| Область | base→bd62e25 (исторический) | base→399c057 (HEAD ревизии) |
| --- | --- | --- |
| Всего файлов | 175 | 179 |
| Чистые +/− всего | +9181 / −1235 | +12245 / −1253 |
| `product_src`, файлов | 71 | 71 |
| `product_src`, чистые +/− | +1194 / −514 | +1194 / −514 |
| `src / C#`, чистые +/− | +1194 / −514 | +1194 / −514 |

Пересчёт `bd62e25` совпадает с историческим `cost-summary.json` полностью (пофайловые массивы равны). Прирост всего diff на HEAD обусловлен только документацией коммита `399c057` (evidence/ADR/README); продуктовый `src` и тесты не менялись. Артефакты: `artifacts/epic98-review/cost-recheck-bd62e25.json`, `cost-head-before.json`.

## 5. Сокращения src: кандидаты и причины отклонения

Безопасных сокращений не реализовано (E09-REQ-47, ветка «нет безопасных сокращений»). Код эпика уже компактен; два выявленных кандидата отклонены:

1. **Дубль `KeyedChannelOperatorAvailability`** (`src/PackCall.Infrastructure/Sending/KeyedChannelOperatorAvailability.cs` и `src/PackCall.Operators/KeyedChannelOperatorAvailability.cs`, по 17 строк, логика идентична). Отклонён: граф допускает общую реализацию в Core (ребро Infrastructure→Operators при этом не возникает), но `PackCall.Core.csproj` не имеет пакетов (`PackageReference` отсутствует), а классу нужны DI Abstractions (`IServiceProviderIsKeyedService`, keyed-разрешение) — размещение в Core добавило бы Core зависимость от DI-пакетов и изменило его границу. Регистрация в `AddRepositories` (`ServiceCollectionExtensions.cs:29`) намеренно покрывает путь `AddCampaignManagement` без операторного пути (комментарий в коде); её удаление ломает разрешение `DeliveryRepository` в тестовых путях, где каталог зарегистрирован через `AddOperatorRoute`, а доступность — нет. Выигрыш ~17 строк не оправдывает риск смены DI-поведения и границы Core.
2. **Дубль валидации URL/таймаута в `TestOperatorSettings.ParseLegacy`** (`src/PackCall.Operators/Email/TestOperatorSettings.cs`, ~18 строк повторяют `Parse(config, key, mode)`). Отклонён: публичный переходный `Parse(config, env)` по контракту читает только `TEST_*` (потребители — `tests/PackCall.Workers.Acceptance/Program.cs`, unit-тесты). Слияние с секционно-зависимым парсером изменило бы контракт метода для конфигураций с секциями `Operators:*` и ключи ошибок; это смена семантики переходного API, запрещённая границами плана.

Защитные проверки и читаемость не приносились в жертву строкам.

## 6. Локальные проверки на итоговом HEAD

Продуктовый HEAD ревизии — `399c05712ff18e95f09daf2367cd987ae0cc18d2` (дерево чистое). Коммит отчёта добавляет только документацию; продуктовое дерево `src/`, `tests/`, `config/` не меняется.

| Проверка | Команда | Результат | Артефакт |
| --- | --- | --- | --- |
| Сборка Release | `dotnet build PackCall.slnx -c Release` | 0 ошибок, 0 предупреждений | `artifacts/epic98-review/build-release.log` |
| UTF-8 | `python scripts/ci/check_utf8_sources.py` | OK: 209 файлов, без U+FFFD | вывод команды |
| CI tools | `python -m unittest discover -s tests/tools/ci -p "test_*.py" -v` | 21 тест, OK | вывод команды |
| Operators tools | `python -m unittest discover -s tests/tools/operators -p "test_*.py" -v` | 14 тестов, OK | вывод команды |
| Offline performance | `uv run --python 3.11 --with pytest==9.2.0 --with jsonschema==4.26.0 python -m pytest tests/tools/performance -q --junitxml=artifacts/python-offline-review.xml` | 79 passed, 79 subtests | `artifacts/python-offline-review.xml` |
| Проверка JUnit | `python scripts/ci/check_junit.py --forbid-skipped artifacts/python-offline-review.xml` | 158 тестов, 0 skipped | вывод команды |
| Полный .NET на PostgreSQL | `python scripts/performance/postgres_tests.py` | 809/809 Passed, 0 Failed, 0 Skipped; `ProbeChannelPostgresTests` в TRX: 0 | `artifacts/performance/ad476b8d-5643-4b6c-bafd-7896e9a04df2/full.trx` |
| SM-2 | в составе `postgres_tests.py` | `WorkerSendsOnlySelectedPairsUsingDraftAddresses` — Passed; `StartRejectsMissingOperatorBeforeWorkerCanCapture` (mixed=False/True) — Passed | тот же TRX |
| SM-6 A | `python tests/acceptance/workers/sm6/run.py` | PASS timeout/exception/cancellation/mismatch/rejection; `false_sent=0`, `false_failed=0`; кампании Completed | `artifacts/acceptance/sm6-a/e5662ce4f718/results.json` |
| SM-6 B/C | `python tests/acceptance/workers/sm6/run_bc.py` | PASS B (SIGKILL, истечение lease, recovery/повторный захват) и C (`StaleResult`, строка/журнал неизменны, 1 терминальная запись, Completed); `false_sent=0`, `false_failed=0` | `artifacts/acceptance/sm6-bc/b5070dbaf0e1/results.json` |
| Mixed Telegram | Compose test-профиль + `probe.py` + `unittest discover -s tests/acceptance/telegram` + `python -B tests/acceptance/telegram/mixed.py packcall-mixed-review` | probe PASS; 4 unittest OK; mixed 5/5 PASS (success, 429 retry_after, 429 no_retry_after, lost_reply, timeout); стенд и том удалены | `artifacts/epic98-review/mixed.log` |
| Сборки образов | `docker build` Api/Worker/Migrator/Email-эмулятор | все 4 образа собраны | `artifacts/epic98-review/docker-*.log` |
| Публикация Migrator | `dotnet publish src/PackCall.Migrator -c Release -o artifacts/epic98-review/migrator-publish` | только Core/Infrastructure/Migrator; `PackCall.Operators.dll` отсутствует | `artifacts/epic98-review/migrator-publish/` |

SM-6 A и B/C выполнены из чистого дерева продуктового HEAD `399c057` (`git status --porcelain` пуст перед запуском); mixed — на отдельном Compose-проекте `packcall-mixed-review` с чистым томом. Реальные отправки и секреты не использовались: только тестовые эмуляторы и in-process отправители.

## 7. Отклонённые и отложенные предложения

- **Наблюдение (не дефект):** асимметрия стража в `DeliveryWorker.BuildLaneGroups` — доступность без каталога отклоняется (`InvalidOperationException`), а каталог без доступности тихо даёт пустые группы. Продуктовый путь недостижим (DI всегда регистрирует оба через `AddRepositories`/`Publish`); воспроизводимого сбоя нет, поэтому по E09-REQ-45 находка отклонена как дефект. Симметричный страж не добавлялся, чтобы не менять поведение тестовых путей.
- **Сокращения:** два кандидата отклонены с причинами (раздел 5).
- **Вопросов владельцу, требующих смены контракта или принятого решения, не выявлено.**

## 8. Ограничения ревизии

- Замер 50 000 доставок (REQ-42) принят из исторического evidence 9.17 без повторного прогона; ревизия не сертифицирует 1M/ч (#27).
- Ревизия — независимое чтение кода/diff и прогон существующего набора проверок; новые сценарии сверх набора не добавлялись, поскольку подтверждённых дефектов нет.
- Сетевая гарантия (REQ-22) проверена по конфигурации Compose и офлайн-матрице `test_compose_profiles.py`; сценарий `egress_isolation.py` не запускался отдельно (требует полного приёмочного стенда operators), его наличие и ссылки подтверждены.
- Прямой запуск хостов из IDE вне сетевой гарантии Docker (решение 4Б ADR 0009) — вне объёма ревизии.
- Ревизия выполнена одним исполнителем без отдельных ревьюеров по направлениям: глубина делегирования в сеансе исчерпана (remaining 0), отклонение зафиксировано в локальном плане. Независимость от исполнителя 9.1–9.17 сохранена чтением фактического diff и кода, а не планов исполнителя.
