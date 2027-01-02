# Проверки v0.1.0-beta.6.1

[Эпик #179](https://github.com/GVMainG/PackCall/issues/179) · [Общий кандидат #194](https://github.com/GVMainG/PackCall/issues/194) · [Сравнение упрощений](simplification.md)

База сравнения — тег `v0.1.0-beta.6.0`, `e05a4719a9a6fdfd4ea349ab6d80377bcacd20c8`.

## Регрессии аудита

Точечные прогоны выполнены в изолированном PostgreSQL 18.6 и SDK 10. Числа относятся к прогонам отдельных задач, в которых зафиксированы команды, SHA и артефакты. Сценарии разных задач могут пересекаться.

| Задача | Проверка | До | После |
|---|---|---|---|
| [#180](https://github.com/GVMainG/PackCall/issues/180) | `DbResiliencePostgresTests`, `DeliveryProcessingServiceTests` | 1 ошибка при блокировке на 6 секунд | 25 прошли |
| [#181](https://github.com/GVMainG/PackCall/issues/181) | `TelegramRegistrationServiceTests`, занятый канал в обеих ветках | 2 исключения | 17 прошли |
| [#182](https://github.com/GVMainG/PackCall/issues/182) | `TelegramRegistrationServiceTests`, `TelegramSubscriberWorkerTests`, `TelegramSubscriptionDeliveryPostgresTests` | 1 поздний `/start` отменяет отписку | 24 прошли |
| [#183](https://github.com/GVMainG/PackCall/issues/183) | `TelegramSubscriberWorkerTests`, ошибка ответа и следующая команда другого чата | 3 ошибки из 5 | 27 прошли |
| [#184](https://github.com/GVMainG/PackCall/issues/184) | `TelegramSubscriberWorkerTests`, сборка Worker и путь регистрации до отписки | 2 ошибки из 3 | 30 прошли |
| [#185](https://github.com/GVMainG/PackCall/issues/185) | `TelegramSubscriberWorkerTests`, `TelegramQuotaPostgresTests`, `TelegramQuotaTests` | 1 проверка, у эмулятора ключ живого бота | 30 прошли |
| [#186](https://github.com/GVMainG/PackCall/issues/186) | `CampaignIdempotencyApiPostgresTests`, `CampaignIdempotencyTests` | 1 ответ `400` вместо `201` | 12 прошли |
| [#187](https://github.com/GVMainG/PackCall/issues/187) | `CampaignReachApiPostgresTests`, панель S20 | `Retry` вместо `Quota` | 7 API-тестов и 34 сценария панели |
| [#188](https://github.com/GVMainG/PackCall/issues/188) | Панель S26, 10 001 запись и два пакета | Запись 10 001 отсутствует | 34 сценария панели |
| [#189](https://github.com/GVMainG/PackCall/issues/189) | `tests/tools/ci`, неполные TRX/JUnit и допуск | 7 ошибок в отрицательных проверках | 32 теста и 3 подтеста |

## Сверка #178

Сценарии повторной попытки после ошибки записи и отмены допуска входят в `DbResiliencePostgresTests`, `WorkerAdmissionTests` и `WorkerPostgresTests`. Первый, промежуточный и последний пропуски журнала проверяются в `DeliveryJournalPostgresTests` и SM-6 E/F.

Различие запросов с переносом строки, повтор прежнего ключа и совместимость со старым отпечатком проверяются в `CampaignIdempotencyApiPostgresTests` и `CampaignIdempotencyTests`. Сценарий панели S31 проверяет пропущенный контакт с `null` в каналах. Неудачные и неполные отчёты проверяются в `tests/tools/ci`, границы второго повтора 120–144 с — в `DeliveryRetryOptionsTests`.

В `DeliveryResultLeasePostgresTests.Result_StaleLease_DoesNotChangeRowOrJournal` отправитель сначала подтверждает допуск. Истечение исходного закрепления проверяется по часам PostgreSQL, после чего тест отпускает результат. При отказе сравниваются строка и журнал, при подтверждённом успехе проверяется допустимый поздний переход в `Sent`.

На `7fba844216a78d6170152af3f2b7da42e2a65114` шесть обычных прогонов по 18 случаев прошли. В тестовой копии вставка `if (state == "expired") await Task.Delay(150);` перед `oldService.ProcessAsync` воспроизвела сбой: два случая со старым окном 50 мс не дождались сигнала отправителя, остальные 16 прошли. TRX сохранены в `artifacts/ci/beta61-epic179/194-lease-before` и `194-lease-stress-before`.

`WorkerRoutePostgresTests.TelegramPaidBudget_TwoWorkersShareLastStarReservationAndKeepCampaignsIndependent` сверяет две параллельные обработки и оба бюджета. Эмулятор получает сетевой вызов только для доставки с резервом; в журнале второй доставки сохраняется `TelegramBudgetUnavailable`.

## Кандидат и общий прогон

- Кандидат `b8a6fdd4d70c38391b998cc4c5c5b8c37f879308` — единственный коммит над beta.6.0. Диапазон `dev`: `a3641ad9f519e531fc8199e18cdb66a7ed2d56b9..048a05d533c8a307a0b1350bcef2fff75754803a`. Дерево кандидата совпало с верхней границей диапазона.
- Проверено 2 января 2027 года из чистой копии. Windows 11, Docker Engine 29.8.2, Python 3.14.5, SDK 10.0.404 в контейнере и PostgreSQL 18.6.

| Проверка | Воспроизведение | Результат |
|---|---|---|
| Полный CI | `py -3.14 scripts/ci/checks.py all --output <каталог>` | 1084 .NET-теста, 138 Python-тестов и 101 подтест, без пропусков. Release build и четыре локальных образа с меткой SHA. `194-local-b8a6fdd/report.json` |
| OpenSpec | `openspec validate --all --strict` | 12 из 12 |
| Панель | `python tests/acceptance/ui/run.py` из окружения с Playwright | 34 сценария, включая S20, S26, S31. `run-20270102-170045/results.json` |
| SM-6 A–F | `py -3.14 tests/acceptance/workers/sm6/run.py` и `py -3.14 tests/acceptance/workers/sm6/run_bc.py` | 8 + 5 сценариев, `false_sent=0`, `false_failed=0`. Прогоны `0907cd60b827`, `2bcbeb71c9f0` |
| Telegram без внешних отправок | Два Worker в каждом из двух проектов Compose, `probe.py`, `unittest discover` и `mixed.py`, затем `mixed.py --paid-budget` для paid | Free: 5 смешанных кампаний и 5 тестов эмулятора. Paid: 2 кампании по 0,1 Stars и 5 тестов эмулятора. `194-telegram/{free,paid}.log` |
| Закрепление под задержкой | Задержка 150 мс перед `oldService.ProcessAsync` только в вариантах `expired`; фильтр `Result_StaleLease_DoesNotChangeRowOrJournal|TelegramPaidBudget_TwoWorkersShareLastStarReservationAndKeepCampaignsIndependent` по `FullyQualifiedName` | Три прогона по 19 тестов, без пропусков. `194-lease-stress-after/run-{1,2,3}.trx` |

Артефакты лежат в `artifacts/ci/beta61-epic179/`, а журналы штатных сценариев — в подкаталогах `candidate/`.

## Обновление, откат и комплект

- Архив beta.6.0 проверен по опубликованному SHA-256 `da4cd75737f5167b3273a35c1663ca424a94d16df02f7bf9ea2b420a8dc61df8`. Образы API и Migrator взяты из манифеста beta.6.0 и манифеста проверенного GitHub-комплекта кандидата. SHA исходников проверены по меткам образов.
- В отдельном проекте `docker-compose.test.yml` подготовлены синтетические данные с активной и отозванной подписками, курсором Telegram, ключом идемпотентности и действующим закреплением. Запущены только PostgreSQL, API и Migrator. Дамп `pg_dump -Fc` проверен командой `pg_restore --list`.
- Обновление и запуск прежних образов выполнены на том же временном томе PostgreSQL. API на обоих этапах вернул прежний ID кампании по ключу и корректно отфильтровал обе подписки. Дамп восстановлен в отдельную тестовую БД. Снимки таблиц до обновления, после него, после отката и после восстановления совпали с хешем `6c677289eef446a94a2ff0824ce816ff3faa0e03e063a1299923c8165feb8cda`. Временные ресурсы удалены.
- Команда репетиции: `py -3.14 <артефакты>/release_rehearsal.py <манифест-кандидата> <zip-beta.6.0> <новый-каталог>` из чистой копии кандидата. Результат: `194-rollback-digests/report.json`.
- `release.py prepare` локально собрал ZIP из проверенного комплекта. SHA-256 файла — `38fd33be9acc6e7d4368fa8e7206e077f0e39ff8c6b17b21bb5cf7ba2d744d81`. Digest OCI-комплекта — `sha256:863dcb77f2fd358d6bcd1556f2ee47eebd04252e8210119dc82a5876396e10bf`.

## Допуск с ветки test

- [GitHub Actions test](https://github.com/GVMainG/PackCall/actions/runs/53307521111) завершился успешно. Пройдены проверки исходников, сборка комплекта, сверка digest и изолированный Runner. Дополнительный стенд переносимости на GitHub запускается только по отдельному профилю.
- Стенд `packcall-isolated-vm105-b61t-b8a6fdd` проверил миграции и панель, смешанную кампанию `Sent / Sent`, запрет исходящего маршрута и восстановление Worker. Отчёт `194-github-stand/report.json` содержит тот же SHA и digest, статус очистки `passed`. ВМ восстановлена до `packcall-clean` и остановлена.
- `py -3.14 scripts/ci/release.py promote --commit b8a6fdd4d70c38391b998cc4c5c5b8c37f879308 --local-report <артефакты>/194-local-b8a6fdd/report.json` подтвердил допуск к fast-forward. Этот SHA владелец подтвердил для продвижения и публикации.

## Продвижение и публикация

- Владелец подтвердил продвижение `b8a6fdd4d70c38391b998cc4c5c5b8c37f879308` и выпуск beta.6.1 после успешных проверок. Ветки `master` и `test` указывают на подтверждённый SHA.
- [GitHub Actions master](https://github.com/GVMainG/PackCall/actions/runs/53310063435) прошёл проверки исходников, сверку с комплектом test и изолированный стенд. Нагрузочный отчёт: 10000 доставок за 54.119 с. Стенд очистил временные ресурсы. ВМ вернулась к снимку packcall-clean и остановлена.
- [v0.1.0-beta.6.1](https://github.com/GVMainG/PackCall/releases/tag/v0.1.0-beta.6.1) опубликован как предварительный выпуск. Объект аннотированного тега `1b78b90518e01e932ac9b62ddbb082b9ee28d889` указывает на подтверждённый коммит. Дата публикации: 01/02/2027 14:32:56.
- ZIP скачан из GitHub Release и сверён с SHA256SUMS и комплектом test. SHA-256 — `38fd33be9acc6e7d4368fa8e7206e077f0e39ff8c6b17b21bb5cf7ba2d744d81`. Манифест ZIP и digest образов совпадают с результатами test и master. Артефакты: `194-published-download/` и `194-master-stand/report.json`.
