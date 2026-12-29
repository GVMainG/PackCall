# Пилот операторов Unisender Go, SMS Aero и ВКонтакте

## Why

Открытый эпик [#121](https://github.com/GVMainG/PackCall/issues/121) проверяет, как существующая архитектура подключает три рабочих маршрута и сохраняет гарантии выбора адресата, изоляции и подтверждения передачи.

## What Changes

- Использовать реализацию Unisender Go и общий стенд из закрытой задачи [#122](https://github.com/GVMainG/PackCall/issues/122). Зависимость [#105](https://github.com/GVMainG/PackCall/issues/105) закрыта.
- Добавить SMS Aero в [#123](https://github.com/GVMainG/PackCall/issues/123) после #122 и закрытой [#109](https://github.com/GVMainG/PackCall/issues/109), затем сообщения сообщества ВКонтакте в [#124](https://github.com/GVMainG/PackCall/issues/124).
- Пройти общую офлайн-матрицу и подтвердить живой приём у одного собственного получателя на каждом маршруте. Операторские идентификаторы и результат сверки сохранить без ключей и адресов.

## Capabilities

### New Capabilities

- `live-messaging-operators` описывает контракты трёх пилотных маршрутов.

### Modified Capabilities

- `contacts` получает адреса SMS и VK.

## Impact

Каталог операторов, правила адресов и текста, Worker, эмуляторы, конфигурация Compose и приёмка. Пилот ограничен исходящим текстом, одним настроенным отправителем на оператора и ручной сверкой результата.
