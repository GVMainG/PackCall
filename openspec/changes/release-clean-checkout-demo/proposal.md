# Выпуск 0.5 с воспроизводимым демо

## Why

Выпуск [#28](https://github.com/GVMainG/PackCall/issues/28) должен позволять воспроизвести демо PackCall на другой машине. Недостающий блокирующий результат — [подтверждение пропускной способности #27](https://github.com/GVMainG/PackCall/issues/27). Предыдущие зависимости [#23](https://github.com/GVMainG/PackCall/issues/23), [#24](https://github.com/GVMainG/PackCall/issues/24) и [#25](https://github.com/GVMainG/PackCall/issues/25) закрыты.

## What Changes

- Проверить документированный путь от чистого checkout до офлайн-демо с mock email и Telegram `fake` без ручных правок. Подготовка и демо укладываются в 30 минут на другой машине после отдельной загрузки образов.
- Связать доказательства SM-1…SM-6, результаты локальных проверок и release notes с выпускаемой ревизией.
- Выпустить `v0.5.0` после выполнения всех критериев допуска.

## Capabilities

### New Capabilities

- `release-05-qualification` описывает условия допуска выпуска 0.5 и воспроизводимого демо.

## Impact

README, сценарий демо, доказательства и release notes. После сертификации beta.5 замеряемый путь Worker, схема, индексы, размеры батчей и инструментация закрепляются для выпуска.
