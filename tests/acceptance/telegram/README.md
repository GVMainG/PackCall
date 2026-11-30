# Локальная приёмка Telegram

Overlay включает `TELEGRAM_SEND_MODE=fake` для API и Worker и направляет `sendMessage` на эмулятор в сети Compose. У эмулятора нет порта на хосте. Адаптер использует фиксированный сегмент `botpackcall-fake`, отклоняет реальный адрес Bot API, токен и перенаправления. Основной запуск без overlay оставляет Telegram отключённым.

Из корня репозитория в PowerShell. Выберите собственное имя Compose-проекта для отдельной БД.

```powershell
$env:DOCKER_REGISTRY = 'packcall-telegram-local/'
$env:TELEGRAM_MOCK_PROFILE = 'free'
$telegramCompose = @('compose', '--env-file', 'docker-compose.test-http.env', '-p', 'packcall-telegram-local', '-f', 'docker-compose.yml', '-f', 'docker-compose.test-http.yml', '-f', 'docker-compose.test-telegram.yml')
docker @telegramCompose up --build -d --wait
docker @telegramCompose exec -T packcall.test-telegram python -B /fixture/probe.py
docker @telegramCompose exec -T packcall.test-telegram python -B -m unittest discover -s /fixture -v
python -B tests/acceptance/telegram/mixed.py packcall-telegram-local
```

`mixed.py` создаёт отдельную кампанию для каждого сценария через API и проверяет записи, обработанные настоящим Worker в PostgreSQL. Для повторного прохода используйте новый проект или очистите собственный тестовый стенд, поскольку у сценариев фиксированные синтетические chat ID.

| Chat ID | Ответ эмулятора | Результат смешанной кампании на первом закреплении |
| --- | --- | --- |
| Обычный синтетический ID | Успех с `message_id` | Две доставки `Sent`, кампания `Completed` |
| `900001` | `429` с `retry_after=2` | Email `Sent`, Telegram `InProgress` |
| `900002` | `429` без `retry_after` | Email `Sent`, Telegram `InProgress` |
| `900003` | Успех через шесть секунд, после таймаута | Email `Sent`, Telegram `InProgress` |
| `900004` | Эмулятор принял запрос и закрыл соединение | Email `Sent`, Telegram `InProgress` |

`test_quotas.py` проверяет точные границы на управляемых часах. Модель использует скользящие окна, общую квоту бота 30 или 1 000 сообщений/с, одну отправку/с в чат и 20/мин в группу (синтетические отрицательные ID). В режиме `paid` повышенная квота действует при явном `allow_paid_broadcast=true`. Только успешные сверх бесплатной квоты увеличивают виртуальный счётчик на 0,1 Stars. Эти значения описывают поведение стенда. [Telegram Bots FAQ](https://core.telegram.org/bots/faq#broadcasting-to-users)

Чтобы проверить платный профиль, смените настройки только эмулятора. `probe.py` отправляет флаг напрямую, а обычный адаптер PackCall отправляет бесплатные запросы.

```powershell
$env:TELEGRAM_MOCK_PROFILE = 'paid'
docker @telegramCompose up -d --no-deps --wait packcall.test-telegram
docker @telegramCompose exec -T packcall.test-telegram python -B /fixture/probe.py
docker @telegramCompose down --volumes
```

В `beta.4` `429` оставляет доставку на текущем закреплении до обычного recovery. Worker продолжает обработку остальных доставок в пакете после ошибки оператора. Пауза по `retry_after` действует в тестах модели эмулятора. Общий планировщик квот и повторов описан отдельно. [Технический проект](../../../docs/architecture/channel-delivery-scheduling.md)

Точечный набор .NET для настроек и HTTP-адаптера запускается отдельно от Compose.

```powershell
dotnet test tests/PackCall.Test --filter 'FullyQualifiedName~TelegramOperator'
```
