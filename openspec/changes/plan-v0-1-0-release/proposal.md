# Proposal

## Why

[Эпик #134](https://github.com/GVMainG/PackCall/issues/134) связывает десять пререлизов с первым стабильным выпуском PackCall. Сейчас отдельные проверки поставки, производительности и демонстрации не покрывают путь от импорта контакта до реальной отправки, ограниченного повтора и сверки на одном кандидате.

## What Changes

- [#127](https://github.com/GVMainG/PackCall/issues/127) завершает переносимый CI/CD. **BREAKING** — исключить Unisender Go из поставки, сохранить историю и запретить автоматическую смену маршрута.
- [#135](https://github.com/GVMainG/PackCall/issues/135) добавляет импорт, поиск, защиту от повторного создания, отмену формирования и проверку охвата.
- [#136](https://github.com/GVMainG/PackCall/issues/136) и [#137](https://github.com/GVMainG/PackCall/issues/137) ограничивают попытки, учитывают поздний успех, срок кампании и связанные повторы. **BREAKING** — клиенты должны понимать `Unknown` и `Cancelled`. Панель переходит к сводке, подробный API сохраняется.
- [#178](https://github.com/GVMainG/PackCall/issues/178) исправляет дефекты аудита beta.3.0: повтор подтверждённой отправки, гонку остановки Worker, пропуски журнала, коллизию Idempotency-Key, ошибку панели, допуск отчётов и диапазон задержки.
- [#138](https://github.com/GVMainG/PackCall/issues/138) и [#139](https://github.com/GVMainG/PackCall/issues/139) добавляют общие квоты, бюджет, изоляцию сбоев, подписки с проверкой email и явный реальный маршрут на Test.
- [#140](https://github.com/GVMainG/PackCall/issues/140) выделяет мониторинг в самостоятельный этап. [#141](https://github.com/GVMainG/PackCall/issues/141) готовит воспроизводимые испытания и автономный показ.
- [#27](https://github.com/GVMainG/PackCall/issues/27) проверяет масштабирование, длительную нагрузку и миллион уникальных приёмов за час. [#28](https://github.com/GVMainG/PackCall/issues/28) проверяет стабильную ревизию на другой машине.

## Capabilities

### New Capabilities

- `observability` — метрики, журналы, трассировки и профили без зависимости рассылки от мониторинга.

### Modified Capabilities

- `contacts` — импорт, поиск и подтверждённая привязка Telegram.
- `campaigns` — повтор запроса, отмена формирования, срок действия и связанные кампании.
- `delivery-processing` — регистрация попыток, исходы, журнал, восстановление и поздний ответ.
- `web-panel` — подтверждение запуска, прогресс и охват.
- `operator-routing` — подписки, доступность, ограничения и бюджет бота.
- `environment-isolation` — готовность отдельных маршрутов и разделение автономного и реального режима.
- `release-evidence` — сопоставимые серии испытаний, демонстрация и порядок допуска кандидатов.

## Impact

Затронуты HTTP API, панель, Worker, Migrator, PostgreSQL, поставка Compose, сеть стендов, проверки и документация. Изменения дополняют `portable-ci-cd`, `certify-beta5-throughput` и `release-clean-checkout-demo`. Пилот [#121](https://github.com/GVMainG/PackCall/issues/121) остаётся отдельной работой. Исторические отчёты и SHA сохраняются.
