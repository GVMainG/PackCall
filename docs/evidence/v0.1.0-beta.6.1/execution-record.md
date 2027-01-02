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
