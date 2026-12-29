# SM‑4. Репетиция офлайн-демо beta.4

**PASS, 2026-12-03.** Одна кампания с одним контактом и двумя каналами завершилась
за **23,70 с** от начала сборки и запуска Compose до проверки через API.
Compose был готов через 22,23 с. Бюджет — 30 минут. Стенд использовал локальный
кэш базовых образов и зависимостей.

| Объект | ID | Статус |
| --- | --- | --- |
| Кампания | `e54fae34-c930-426e-8fd4-cbeade6cb734` | `Completed` |
| Email через тестовый HTTP-оператор | `56ca8b98-d4c6-49bd-8342-43f205789ccf` | `Waiting → Sent` |
| Telegram через локальный Bot API в профиле `free` | `dbe0761c-8d28-4e6d-8426-77b025b047bf` | `Waiting → Sent` |

У обеих доставок один `recipientId` — `00c5c3c1-ce0b-4224-a8c1-5e35405c2469`.
API подтвердил ровно две доставки, с адресами `sm4@example.test` и `123456`.
Проект Compose `packcall-sm4-ac2cb68e` стартовал с пустой PostgreSQL.
После проверки контейнеры, сеть и тестовый том удалены.

Контрольный запуск команды ниже на новом томе также дал две доставки `Sent`
и кампанию `13672fc3-d323-49a0-922a-d4834071de6f` в статусе `Completed` за 12,51 с.

## Исходники и окружение

- Чистый временный checkout `2378a55004a0a7fb78f3718d5387a4d9b20ee396` из
  `gv` (`6410e5d6bbb52b66c8518d011273f2f8266af727`) с текущими изменениями
  кандидата. Git tree: `6427b61df708d73e53c05ede9ff489b72c6a5925`. SHA относится
  к репетиции. SHA выпуска будет определён отдельно.
- Docker Desktop, Engine 29.8.2, Compose v5.6.0, linux/amd64, 16 логических
  CPU и 20,9 ГиБ RAM в Docker VM. Worker .NET 10.0.15, PostgreSQL 18.6,
  эмулятор Telegram Python 3.12.10.
- В checkout отсутствовал `.env`. Использовался отслеживаемый
  `docker-compose.test-http.env` с тестовыми значениями и overlay Telegram fake.
  Во время доставки оба оператора доступны по внутренним адресам Compose.

## Повторить один сценарий

Запустите из корня чистого checkout в PowerShell. Базовые образы должны быть
доступны до отсчёта времени. Для первой сборки может понадобиться загрузка зависимостей.

```powershell
$ErrorActionPreference = 'Stop'
foreach ($name in @('TELEGRAM_BOT_TOKEN','TELEGRAM_TEST_CHAT_ID','TELEGRAM_API_BASE_URL',
        'TELEGRAM_SEND_MODE','COMPOSE_ENV_FILES','COMPOSE_PROFILES')) {
    Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
}
$project = 'packcall-sm4-' + [guid]::NewGuid().ToString('N').Substring(0,8)
$env:DOCKER_REGISTRY = "$project/"
$env:TELEGRAM_MOCK_PROFILE = 'free'
$compose = @('compose','--env-file','docker-compose.test-http.env','-p',$project,
    '-f','docker-compose.yml','-f','docker-compose.test-http.yml',
    '-f','docker-compose.test-telegram.yml')
$timer = [Diagnostics.Stopwatch]::StartNew()
try {
    docker @compose up --build -d --wait --wait-timeout 180
    if ($LASTEXITCODE -ne 0) { throw 'Compose start failed' }
    $api = 'http://' + (docker @compose port packcall.api 8080)
    if ($LASTEXITCODE -ne 0) { throw 'Could not resolve API port' }

    $email = 'sm4@example.test'
    $chatId = '123456'
    $contactBody = @{ channels = @(
        @{ channel = 'email'; address = $email },
        @{ channel = 'telegram'; address = $chatId }
    ) } | ConvertTo-Json -Depth 4
    $contact = Invoke-RestMethod "$api/api/contacts" -Method Post -ContentType application/json -Body $contactBody -TimeoutSec 10
    $campaignBody = @{
        name = 'SM-4 offline demo'
        messageText = 'PackCall SM-4'
        selection = 'contactIds'
        contactIds = @($contact.id)
        channels = @('email','telegram')
    } | ConvertTo-Json
    $campaign = Invoke-RestMethod "$api/api/campaigns" -Method Post -ContentType application/json -Body $campaignBody -TimeoutSec 10
    $url = "$api/api/campaigns/$($campaign.id)"
    $initial = (Invoke-RestMethod "$url/deliveries" -TimeoutSec 10).items
    if (@($initial).Count -ne 2 -or
        @($initial | Where-Object { $_.recipientId -eq $contact.id -and $_.status -eq 'Waiting' }).Count -ne 2) {
        throw 'Expected two Waiting deliveries for this contact'
    }

    Invoke-RestMethod "$url/start" -Method Post -TimeoutSec 10 | Out-Null
    $deadline = $timer.Elapsed.Add([TimeSpan]::FromSeconds(60))
    do {
        $items = (Invoke-RestMethod "$url/deliveries" -TimeoutSec 10).items
        $status = (Invoke-RestMethod $url -TimeoutSec 10).campaign.status
        if ($status -eq 'Completed' -and @($items | Where-Object status -eq 'Sent').Count -eq 2) { break }
        Start-Sleep -Milliseconds 250
    } while ($timer.Elapsed -lt $deadline)
    $timer.Stop()

    $addresses = @($items | Where-Object { $_.recipientId -eq $contact.id -and $_.status -eq 'Sent' } |
        ForEach-Object recipientEmail | Sort-Object)
    if ($status -ne 'Completed' -or @($items).Count -ne 2 -or
        ($addresses -join ',') -ne "$chatId,$email" -or $timer.Elapsed.TotalMinutes -gt 30) {
        throw 'SM-4 acceptance failed'
    }
    $items | Select-Object id,recipientId,recipientEmail,status
    "Campaign $($campaign.id): $status in $($timer.Elapsed.TotalSeconds) s"
} finally {
    docker @compose down --volumes
    if ($LASTEXITCODE -ne 0) { throw 'Compose cleanup failed' }
}
```
