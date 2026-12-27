# Локальная приёмка Telegram

Тестовый стенд `docker-compose.test.yml` включает canonical `Operators__telegram__telegram-bot__Enabled=true` для API и Worker в окружении `test` и направляет `sendMessage` на эмулятор в сети Compose. У эмулятора нет порта на хосте. Адаптер использует фиксированный сегмент `botpackcall-fake`, отклоняет реальный адрес Bot API, токен и перенаправления. Переключатель `TELEGRAM_SEND_MODE` упразднён ([ADR 0009](../../../docs/adr/0009-environment-isolation.md)). Тестовый файл включает оба Email-модуля, поэтому `mixed.py` передаёт явный `operators` и использует `EmailMockAgnosticHttp`; `TEST_SENDER_MODE` Compose не нужен.

Из корня репозитория в PowerShell. Выберите собственное имя Compose-проекта для отдельной БД.
Тестовый файл публикует стабильные порты 8080 (API) и 8081 (панель): освободите их
или задайте `PACKCALL_API_PORT=0`/`PACKCALL_UI_PORT=0`, как в сниппете ниже.

```powershell
$env:DOCKER_REGISTRY = 'packcall-telegram-local/'
$env:TELEGRAM_MOCK_PROFILE = 'free'
$env:PACKCALL_API_PORT = '0'
$env:PACKCALL_UI_PORT = '0'
$telegramCompose = @('compose', '-p', 'packcall-telegram-local', '-f', 'docker-compose.test.yml')
docker @telegramCompose up --build -d --wait
docker @telegramCompose exec -T packcall.test-telegram python -B /tests/acceptance/telegram/probe.py
docker @telegramCompose exec -T packcall.test-telegram python -B -m unittest discover -s /tests/acceptance/telegram -v
python -B tests/acceptance/telegram/mixed.py packcall-telegram-local
```

`mixed.py` создаёт отдельную кампанию для каждого сценария через API и проверяет записи, обработанные настоящим Worker в PostgreSQL. Для повторного прохода используйте новый проект или очистите собственный тестовый стенд, поскольку у сценариев фиксированные синтетические chat ID.

| Chat ID | Ответ эмулятора | Результат смешанной кампании на первом закреплении |
| --- | --- | --- |
| Обычный синтетический ID | Успех с `message_id` | Две доставки `Sent`, кампания `Completed` |
| `900001` | `429` с `retry_after=2` | Email `Sent`, Telegram `InProgress` |
| `900002` | `429` без `retry_after` | Email `Sent`, Telegram `InProgress` |
| `900005` | Временный `429` с `retry_after=2` | Email `Sent`, Telegram `Sent` после паузы и повтора |
| `900003` | Успех через шесть секунд, после таймаута | Email `Sent`, Telegram `InProgress` |
| `900004` | Эмулятор принял запрос и закрыл соединение | Email `Sent`, Telegram `InProgress` |

`test_quotas.py` проверяет точные границы на управляемых часах. Модель использует скользящие окна, общую квоту бота 30 или 1 000 сообщений/с, одну отправку/с в чат и 20/мин в группу (синтетические отрицательные ID). В режиме `paid` повышенная квота действует при явном `allow_paid_broadcast=true`. Только успешные сверх бесплатной квоты увеличивают виртуальный счётчик на 0,1 Stars. Эти значения описывают поведение стенда. [Telegram Bots FAQ](https://core.telegram.org/bots/faq#broadcasting-to-users)

Чтобы проверить платный профиль, смените настройки только эмулятора. `probe.py` отправляет флаг напрямую, а обычный адаптер PackCall отправляет бесплатные запросы.

```powershell
$env:TELEGRAM_MOCK_PROFILE = 'paid'
docker @telegramCompose up -d --no-deps --wait packcall.test-telegram
docker @telegramCompose exec -T packcall.test-telegram python -B /tests/acceptance/telegram/probe.py
docker @telegramCompose down --volumes
```

PostgreSQL выдаёт разрешения на отправку одному боту с интервалом 33,5 мс (до 29,85 разрешения/с). Worker одной БД делят одну строку квоты. В `test` используется тестовый ключ `0`, в `prod` — ID, подтверждённый `getMe`. При двух или более циклах Worker один цикл захватывает доставки Telegram, остальные обрабатывают email. При одном цикле Worker обрабатывает оба канала в общей очереди.

Подтверждённый ответ `429` с положительным целым `retry_after` продлевает общую паузу бота и задаёт самое раннее время повтора доставки. После наступления этого времени очередной проход восстановления возвращает доставку в очередь. При ответе без корректного `retry_after`, потере ответа или таймауте действует исходный срок закрепления. [Технический проект](../../../docs/architecture/channel-delivery-scheduling.md)

Точечный набор .NET для настроек и HTTP-адаптера запускается отдельно от Compose.

```powershell
dotnet test tests/PackCall.Test --filter 'FullyQualifiedName~TelegramOperator'
```

## Живая проверка

Откройте личный чат своего бота и нажмите `/start`. В игнорируемом Git файле
`.env` задайте `POSTGRES_PASSWORD`, `TELEGRAM_ENABLED=true`, `TELEGRAM_BOT_TOKEN`
и числовой `TELEGRAM_TEST_CHAT_ID` этого чата (шаблон — `docker-compose.env`).
Живая проверка выполняется в окружении `prod`: отдельное имя Compose-проекта
и отдельный том для пустой БД, явные `-f` (dev-only `docker-compose.override.yml`
не подмешивается). Prod-файл по умолчанию выключает Telegram и не требует реквизитов;
live-модуль включает env-переключатель `TELEGRAM_ENABLED=true`. Compose-профили
не используют `TEST_*`. Настройки chat ID получают Api и Worker, токен — только Worker.
Migrator свежей
БД автоматически закрепляет маркер `prod`; существующая БД без маркера требует
`--confirm-environment=prod`, несовпадение маркера всегда останавливает запуск.
Используйте свежее уникальное имя проекта и новый том: не переиспользуйте имя
`packcall-telegram-live` со старым томом — иначе владелец подтвердит старую
test-БД как prod.

```powershell
$liveProject = 'packcall-telegram-live-' + (Get-Date -Format 'yyyyMMdd-HHmmss')
$env:PACKCALL_API_PORT = '0'
$env:PACKCALL_UI_PORT = '0'
$liveCompose = @('compose', '--env-file', 'docker-compose.env', '--env-file', '.env',
    '-p', $liveProject, '-f', 'docker-compose.prod.yml')
docker @liveCompose up --build -d --wait
$api = 'http://' + (docker @liveCompose port packcall.api 8080)
```

API доступен на случайном порту loopback-интерфейса (`PACKCALL_API_PORT=0`; без него
используется стабильный 8080). Compose передаёт токен
только Worker. Worker проверяет токен через `getMe` при подготовке отправителей
после проверки схемы и маркера БД (`SchemaGate`), до первого захвата доставок и recovery;
регистрация модуля в DI сетевых вызовов не выполняет. Отказ `getMe` завершает запуск
с безопасным кодом ошибки. Api токен не получает и `getMe` не вызывает. HTTP-трассировка
сетевого стека и полный вывод `docker compose config` могут включать токен,
поэтому для приёмки достаточно журналов сервисов. [Telegram Bot API](https://core.telegram.org/bots/api#getme).

В PowerShell укажите тот же chat ID, что в `.env`, и создайте кампанию с одним контактом.

```powershell
$chatId = 'числовой ID тестового чата'
$contactBody = @{ channels = @(@{ channel = 'telegram'; address = $chatId }) } | ConvertTo-Json -Depth 4
$contact = Invoke-RestMethod "$api/api/contacts" -Method Post -ContentType application/json -Body $contactBody
$campaignBody = @{
    name = 'Telegram live smoke'
    messageText = 'PackCall Telegram live smoke'
    selection = 'contactIds'
    contactIds = @($contact.id)
    channels = @('telegram')
} | ConvertTo-Json -Depth 4
$campaign = Invoke-RestMethod "$api/api/campaigns" -Method Post -ContentType application/json -Body $campaignBody
Invoke-RestMethod "$api/api/campaigns/$($campaign.id)/start" -Method Post
Invoke-RestMethod "$api/api/campaigns/$($campaign.id)/deliveries"
docker @liveCompose logs packcall.worker
```

После обработки проверьте одну доставку `Sent` и запись Worker
`Telegram accepted delivery … with message ID …` с тем же ID доставки.
Запись содержит идентификаторы доставки и сообщения. Для адресов вне разрешённого
чата Worker возвращает `TelegramChatNotAllowed` без вызова Bot API.
