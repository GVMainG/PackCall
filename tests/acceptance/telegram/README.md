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
| `900001` | `429` с `retry_after=2` | Email `Sent`, Telegram `Waiting` до следующего разрешения |
| `900002` | `429` без срока | Email `Sent`, Telegram `Waiting`, бот на паузе не менее 60 секунд |
| `900005` | Временный `429` с `retry_after=2` | Email `Sent`, Telegram `Sent` после паузы и повтора |
| `900003` | Успех через шесть секунд, после таймаута | Email `Sent`, Telegram `InProgress` |
| `900004` | Эмулятор принял запрос и закрыл соединение | Email `Sent`, Telegram `InProgress` |
| `900006` | Первый вызов ждёт и закрывает соединение до приёма. Следующий вызов обрабатывается штатно | Стенд завершает Worker после начала первого вызова и проверяет отправку новым Worker |

`test_quotas.py` проверяет точные границы на управляемых часах. Модель использует скользящие окна, общую квоту бота 30 или 1 000 сообщений/с, одну отправку/с в чат и 20/мин в группу (синтетические отрицательные ID). В режиме `paid` повышенная квота действует при явном `allow_paid_broadcast=true`. Только успешные сверх бесплатной квоты увеличивают виртуальный счётчик на 0,1 Stars. Эти значения описывают поведение стенда. [Telegram Bots FAQ](https://core.telegram.org/bots/faq#broadcasting-to-users)

В тестовом Compose `TELEGRAM_MOCK_PROFILE=paid` включает платный режим эмулятора и адаптера. В рабочем Compose режим задаёт `TELEGRAM_BROADCAST_MODE`, по умолчанию `free`. Значение `paid` требует явного выбора. `TELEGRAM_MESSAGES_PER_SECOND` ограничивает скорость (1–30 для `free`, 1–1000 для `paid`). Все Worker одного бота должны использовать одинаковые настройки. Панель показывает режим и скорость в списке операторов, API возвращает их в `GET /api/operators`.

Для платной кампании укажите бюджет в Stars при создании кампании или связанного повтора. В API это поле `telegramBudgetStars` с точностью до 0,1. По умолчанию бюджет равен нулю, в том числе для прежних кампаний. При нехватке бюджета Worker отклоняет доставку до HTTP. Это не затрагивает бюджет других кампаний. Перед платным вызовом Worker резервирует 0,1 Stars. При подтверждённом отказе резерв возвращается. При успехе или неопределённом исходе резерв сохраняется и отражает верхнюю границу расхода, которую API возвращает в `telegramReservedStars`.

```powershell
$env:TELEGRAM_MOCK_PROFILE = 'paid'
docker @telegramCompose up --build -d --wait --scale packcall.worker=2
docker @telegramCompose exec -T packcall.test-telegram python -B /tests/acceptance/telegram/probe.py
python -B tests/acceptance/telegram/mixed.py packcall-telegram-local --paid-budget
docker @telegramCompose down --volumes
```

По умолчанию PostgreSQL выдаёт разрешения одному боту с интервалом 33,5 мс в бесплатном режиме и 1 мс в платном. Worker одной БД делят одну строку квоты. В `test` используется тестовый ключ `0`, в `prod` — ID, подтверждённый `getMe`. При двух или более циклах Worker один цикл захватывает доставки Telegram, остальные обрабатывают email. При одном цикле Worker обрабатывает оба канала в общей очереди.

Подтверждённый `429` возвращает доставку в очередь и продлевает общую паузу бота.
Срок берётся из `retry_after`, затем из HTTP `Retry-After`. При отсутствии обоих сроков Worker пишет предупреждение и ставит паузу на 60 секунд.
Перезапуск и возобновление кампании сохраняют более длинную действующую паузу. При потере ответа, противоречивом ответе или таймауте действует восстановление по сроку закрепления. [Технический проект](../../../docs/architecture/channel-delivery-scheduling.md)

Три последовательные сетевые ошибки, тайм-ауты или ответы `5xx` открывают защитную паузу. После окончания паузы только один Worker получает право проверки на 20 секунд. Он выполняет `getMe` и при успехе обрабатывает одну готовую доставку. Следующий временный сбой увеличивает паузу. По умолчанию интервалы составляют 30, 60, 120, 240 и 300 секунд. После последнего интервала защита повторяет 300 секунд. Для настройки задайте `TELEGRAM_CIRCUIT_INTERVALS_SECONDS` как список положительных целых чисел через запятую.

Точечный набор .NET для настроек и HTTP-адаптера запускается отдельно от Compose.

```powershell
dotnet test tests/PackCall.Test --filter 'FullyQualifiedName~TelegramOperator'
```

## Регистрация подписчика

Живой Worker после успешного `getMe` читает входящие сообщения через `getUpdates`.
В личном диалоге `/start` или первое сообщение запрашивает email. Worker отправляет
одноразовый код по SMTP и принимает его только в исходном диалоге. Код действует 10 минут.
Повторное событие использует прежний код до подтверждения. После подтверждения код недействителен.
Массовые письма этот путь не выполняет.

Для SMTP задайте `TELEGRAM_SMTP_HOST` и `TELEGRAM_SMTP_FROM`. Необязательные настройки:
`TELEGRAM_SMTP_PORT` (по умолчанию 25), `TELEGRAM_SMTP_USE_SSL`,
`TELEGRAM_SMTP_USERNAME` и `TELEGRAM_SMTP_PASSWORD`. Все они передаются только Worker.
При ошибке SMTP Worker повторяет отправку того же кода. Коды и адреса не пишутся в журналы.

После верного кода Worker дополняет существующий контакт по email или chat ID либо создаёт один.
Если адреса принадлежат разным контактам, записи не объединяются автоматически.
Повтор подтверждения не создаёт дубликат. Fake-маршрут не запускает входящий polling.

`/stop` в личном диалоге отзывает подписку только на текущего бота. Повторный `/start`
возобновляет её без нового SMTP-кода и не создаёт другой контакт. Живой Worker проверяет
подписку перед каждой новой попыткой, включая ручной повтор. После `/stop` новый Bot API-вызов
не начинается. Уже начатый запрос может завершиться. Email и fake Telegram не используют эту проверку.
Смена адреса контакта не переносит подписку и не меняет адрес в сформированной доставке.
Ручной импорт chat ID не подтверждает владение адресом и не создаёт активную подписку.

## Живая проверка

### Явный реальный Test

Автономный `docker-compose.test.yml` оставляет Worker только во internal default и не принимает
реальные секреты. Для реального Test-бота добавьте `docker-compose.test-live.yml`.
Он включает отдельный маршрут `telegram/telegram-bot-live`, сохраняет fake `telegram/telegram-bot`
на той же БД и подключает Worker к default и edge. `TELEGRAM_TEST_BOT_TOKEN` получает только Worker.
Api и Migrator токен не получают.

```powershell
$env:TELEGRAM_TEST_BOT_TOKEN = 'токен отдельного Test-бота'
$testLiveCompose = @('compose', '-p', 'packcall-telegram-test-live',
    '-f', 'docker-compose.test.yml', '-f', 'docker-compose.test-live.yml')
docker @testLiveCompose config --quiet
python tests/acceptance/operators/preflight.py -p packcall-telegram-test-live `
    -f docker-compose.test.yml -f docker-compose.test-live.yml
docker @testLiveCompose up --build -d --wait
```

Не добавляйте override к автономным, нагрузочным и демонстрационным проверкам.
Для остановки используйте `docker @testLiveCompose stop` с сохранением тома.

### Проверка в Prod

Откройте личный чат своего бота. В игнорируемом Git файле
`.env` задайте `POSTGRES_PASSWORD` и `TELEGRAM_BOT_TOKEN`
(шаблон — `docker-compose.env`).
Живая проверка выполняется в окружении `prod`: отдельное имя Compose-проекта
и отдельный том для пустой БД, явные `-f` (dev-only `docker-compose.override.yml`
не подмешивается). Prod-файл по умолчанию выключает Telegram и не требует реквизитов;
live-модуль включает env-переключатель `TELEGRAM_ENABLED=true`. Compose-профили
не используют `TEST_*`. Токен получает только Worker, чаты не ограничены одним значением.
Migrator свежей
БД автоматически закрепляет маркер `prod`; существующая БД без маркера требует
`--confirm-environment=prod`, несовпадение маркера всегда останавливает запуск.
Используйте свежее уникальное имя проекта и новый том: не переиспользуйте имя
`packcall-telegram-live` со старым томом — иначе владелец подтвердит старую
test-БД как prod.

```powershell
$liveProject = 'packcall-telegram-live-' + (Get-Date -Format 'yyyyMMdd-HHmmss')
$env:TELEGRAM_ENABLED = 'true'
$env:PACKCALL_API_PORT = '0'
$env:PACKCALL_UI_PORT = '0'
$liveCompose = @('compose', '--env-file', 'docker-compose.env', '--env-file', '.env',
    '-p', $liveProject, '-f', 'docker-compose.prod.yml')
```

API доступен на случайном порту loopback-интерфейса (`PACKCALL_API_PORT=0`; без него
используется стабильный 8080). Compose передаёт токен
только Worker. После проверки схемы, маркера БД и локальных настроек Worker запускает
восстановление и доступные маршруты. Маршрут Telegram начинает захват только после успешного `getMe`.
При временном сбое Worker повторяет проверку каждые 5 секунд. Подтверждённое отклонение токена
оставляет маршрут выключенным до исправления токена и перезапуска Worker.
Api токен не получает и `getMe` не вызывает. HTTP-трассировка
сетевого стека и полный вывод `docker compose config` могут включать токен,
поэтому для приёмки достаточно журналов сервисов. [Telegram Bot API](https://core.telegram.org/bots/api#getme).

Отправьте боту новый маркер `packcall-live-<номер>` в личном чате. Не используйте сохранённый
`TELEGRAM_TEST_CHAT_ID`: чат определяется через `getUpdates`. Следующий код подтверждает обновления,
чтобы Worker не отправил автоматический ответ на `/start`.

```powershell
$token = 'токен согласованного бота'
$updates = Invoke-RestMethod "https://api.telegram.org/bot$token/getUpdates" -Method Post `
    -ContentType application/json -Body (@{ timeout = 0; allowed_updates = @('Message') } | ConvertTo-Json)
$match = @($updates.result | Where-Object {
    $_.Message.chat.type -eq 'private' -and $_.Message.text -match 'packcall-live-' })[-1]
if (-not $match) { throw 'Новый маркер не найден' }
$chatId = [string]$match.Message.chat.id
$me = Invoke-RestMethod "https://api.telegram.org/bot$token/getMe"
$botId = [string]$me.result.id
Invoke-RestMethod "https://api.telegram.org/bot$token/getUpdates" -Method Post `
    -ContentType application/json -Body (@{ offset = ([long]$match.update_id + 1); timeout = 0;
        allowed_updates = @('Message') } | ConvertTo-Json)
docker @liveCompose up --build -d --wait packcall.db packcall.migrator packcall.api
$api = 'http://' + (docker @liveCompose port packcall.api 8080)
$contactBody = @{ channels = @(@{ channel = 'telegram'; address = $chatId }) } | ConvertTo-Json -Depth 4
$contact = Invoke-RestMethod "$api/api/contacts" -Method Post -ContentType application/json -Body $contactBody
$dbUser = 'packcall'
$dbName = 'packcall'
$sql = "INSERT INTO telegram_registration_sessions " +
    "(id,bot_id,chat_id,code_attempts,contact_id,confirmed_at,created_at,updated_at) " +
    "VALUES (gen_random_uuid(),$botId,$chatId,0,'$($contact.id)',clock_timestamp(),clock_timestamp(),clock_timestamp());"
docker @liveCompose exec -T packcall.db psql -U $dbUser -d $dbName -v ON_ERROR_STOP=1 -c $sql
$campaignBody = @{
    name = 'Telegram live smoke'
    messageText = 'PackCall Telegram live smoke'
    selection = 'contactIds'
    contactIds = @($contact.id)
    channels = @('telegram')
    operators = @(@{ channel = 'telegram'; name = 'telegram-bot' })
} | ConvertTo-Json -Depth 4
$campaign = Invoke-RestMethod "$api/api/campaigns" -Method Post -ContentType application/json -Body $campaignBody
docker @liveCompose up -d --wait packcall.worker
Invoke-RestMethod "$api/api/campaigns/$($campaign.id)/start" -Method Post
Invoke-RestMethod "$api/api/campaigns/$($campaign.id)/deliveries"
docker @liveCompose exec -T packcall.db psql -U $dbUser -d $dbName -c `
    "SELECT delivery_status,attempt_count,outcome_count FROM deliveries WHERE campaign_id='$($campaign.id)';"
docker @liveCompose stop packcall.worker
```

Входящее сообщение подтверждает владение чатом только для этой узкой проверки. Поэтому в новой
тестовой БД создаётся подтверждённая регистрационная запись без SMTP. Это не сценарий регистрации
пользователя и не массовая отправка. Проверьте одну доставку `Sent`, одну попытку и одну запись
`AcceptedByProvider` в `delivery_status_journal`. После подтверждения получения владельцем удалите
только созданный проект и его временный том: `docker @liveCompose down --volumes`.
Токен, chat ID и личные сообщения не включайте в отчёт.
