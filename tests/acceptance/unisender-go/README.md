# Локальная приёмка Unisender Go

> **Статус (эпик #127, [#142](https://github.com/GVMainG/PackCall/issues/142)).** Пара `email/UnisenderGo`
> исключена из состава поставки: модуль сохранён в коде, но не обнаруживается каталогом Api и Worker
> и не входит в комплект выпуска. Процедура ниже — историческая приёмка живого пилота
> [#122](https://github.com/GVMainG/PackCall/issues/122); в текущем выпуске overlay не включает маршрут.

Тестовый overlay `docker-compose.test-unisender-go.yml` из этого каталога поверх `docker-compose.test.yml` включает пару
`email/UnisenderGo` в Api и Worker и добавляет эмулятор `packcall.test-unisender-go` во внутренней сети.
В test адаптер ходит только в эмулятор: реальный ключ `UNISENDER_GO_API_KEY` и официальный хост
`goapi.unisender.ru` запрещены кодом ([ADR 0009](../../../docs/adr/0009-environment-isolation.md)).
Ключ в test — фиксированная тестовая константа `0`, эмулятор принимает только её.
Базовые файлы Compose не меняются: preflight по-прежнему ждёт ровно 7 сервисов test и 5 сервисов prod.

Из корня репозитория в PowerShell. Выберите собственное имя Compose-проекта для отдельной БД.
Тестовый файл публикует стабильные порты 8080 (API) и 8081 (панель): освободите их
или задайте `PACKCALL_API_PORT=0`/`PACKCALL_UI_PORT=0`, как в сниппете ниже.

```powershell
$env:DOCKER_REGISTRY = 'packcall-unisender-local/'
$env:PACKCALL_API_PORT = '0'
$env:PACKCALL_UI_PORT = '0'
$unisenderCompose = @('compose', '-p', 'packcall-unisender-local',
    '-f', 'docker-compose.test.yml', '-f', 'tests/acceptance/unisender-go/docker-compose.test-unisender-go.yml')
docker @unisenderCompose up --build -d --wait
python -B -m unittest discover -s tests/acceptance/unisender-go -p 'test_*.py' -v
python -B tests/acceptance/unisender-go/mixed.py packcall-unisender-local
docker @unisenderCompose down
```

`mixed.py` создаёт отдельную кампанию для каждого сценария через API с явным
`operators: [{"channel":"email","name":"UnisenderGo"}]` и проверяет записи, обработанные настоящим
Worker в PostgreSQL, журнал запросов эмулятора и журнал Worker. Для повторного прохода используйте
новый проект: у сценариев фиксированные синтетические адреса, а окно дедупликации эмулятора живёт
до перезапуска контейнера.

Сценарий задаётся local-part адреса получателя; неизвестный local-part ведёт себя как `ok`.

| Local-part | Ответ эмулятора | Результат кампании |
| --- | --- | --- |
| `ok` (и любой другой) | `200` `status=success` с `job_id` | Доставка `Sent`, кампания `Completed`, `job_id` в журнале Worker |
| `fail` | `200`, наш адрес в `failed_emails` | Доставка `Failed` с кодом `UnisenderGoRejected` |
| `reject` | `400`, код `204` (отказ всем адресатам) | Доставка `Failed` с кодом `UnisenderGoRejected` |
| `rate` | Первый запрос `429` с `Retry-After: 2`, повтор успешен | `InProgress` (отложенный захват) → `Sent` после паузы и recovery |
| `ratenoheader` | `429` без `Retry-After` | `InProgress`, терминальной записи нет (исход неизвестен) |
| `lost` | Первый запрос ключа принят и соединение разорвано; повтор в минутном окне — `400` код `1573`; после окна — успех | `InProgress` без терминальной записи; после сдвига часов окна — `Sent` |

Часы эмулятора виртуальные и управляются тестом: `POST /control/advance` с `{"seconds": N}` сдвигает
время, `GET /requests` отдаёт журнал адресов и ключей идемпотентности. Окно дедупликации по
`idempotence_key` — 60 виртуальных секунд; `idempotence_key` равен `DeliveryId` в каждой попытке.
Сценарий `lost` использует закрепление 90 с: повтор приходит после recovery, когда виртуальные часы
ещё внутри минуты, поэтому эмулятор отвечает `1573` (`UnisenderGoDuplicateException`), и только
после `advance(60)` доставка завершается. `test_emulator.py` проверяет те же границы на управляемых
часах без Compose, включая выход ровно за минуту.

Точечный набор .NET для настроек и HTTP-адаптера запускается отдельно от Compose:

```powershell
dotnet test tests/PackCall.Test --filter 'FullyQualifiedName~UnisenderGo&Category=Unit'
dotnet test tests/PackCall.Test --filter 'FullyQualifiedName~UnisenderGoOperatorHttpTests'
```

## Живая проверка (мейнтейнер, hitl)

Живую отправку выполняет мейнтейнер вручную; автоматические прогоны этого файла её не делают.
Предварительно подтвердите свой домен и его DNS-записи в кабинете Unisender Go, создайте API-ключ
и возьмите собственный ящик на подтверждённом домене как получателя. Отправитель `FromEmail` тоже
должен быть на подтверждённом домене. Бесплатный тариф ограничивает отправку адресами подтверждённых
доменов. [Подключение Unisender Go](https://godocs.unisender.ru/get-started) · [Справочник API](https://godocs.unisender.ru/web-api-ref)

В игнорируемом Git файле `.env` задайте `POSTGRES_PASSWORD`, `UNISENDER_GO_API_KEY`,
`UNISENDER_GO_SUBJECT` и `UNISENDER_GO_FROM_EMAIL` (шаблон — `docker-compose.env`).
Overlay `docker-compose.prod-unisender-go.yml` из этого каталога включает пару в Api и Worker, передаёт ключ только
Worker и ограничивает пилот одной доставкой за раз (`Parallelism=1`, `BatchSize=1`). Таймаут запроса
задаёт `Operators__email__UnisenderGo__TimeoutSeconds` (0 < значение <= 30, по умолчанию overlay — 30 с;
переопределяется `UNISENDER_GO_TIMEOUT_SECONDS`): живому API нужен запас на первый вызов с холодным DNS.
Живая проверка выполняется в окружении `prod`: отдельное имя Compose-проекта и отдельный том для
пустой БД, явные `-f` (dev-only `docker-compose.override.yml` не подмешивается). Migrator свежей БД
автоматически закрепляет маркер `prod`; существующая БД без маркера требует `--confirm-environment=prod`,
несовпадение маркера всегда останавливает запуск. Используйте свежее уникальное имя проекта и новый
том: не переиспользуйте старое имя с прежним томом, иначе владелец подтвердит старую test-БД как prod.

```powershell
$liveProject = 'packcall-unisender-live-' + (Get-Date -Format 'yyyyMMdd-HHmmss')
$env:PACKCALL_API_PORT = '0'
$env:PACKCALL_UI_PORT = '0'
$liveCompose = @('compose', '--env-file', 'docker-compose.env', '--env-file', '.env',
    '-p', $liveProject, '-f', 'docker-compose.prod.yml', '-f', 'tests/acceptance/unisender-go/docker-compose.prod-unisender-go.yml')
docker @liveCompose up --build -d --wait
$api = 'http://' + (docker @liveCompose port packcall.api 8080)
```

API доступен на случайном порту loopback-интерфейса. Compose передаёт ключ только Worker; Api ключ
не читает и пару публикует без секрета. Полный вывод `docker compose config` и HTTP-трассировка могут
включать ключ, поэтому для приёмки достаточно журналов сервисов.

В PowerShell создайте контакт с собственным ящиком и кампанию с явным выбором пары:

```powershell
$address = 'ваш ящик на подтверждённом домене'
$contactBody = @{ channels = @(@{ channel = 'email'; address = $address }) } | ConvertTo-Json -Depth 4
$contact = Invoke-RestMethod "$api/api/contacts" -Method Post -ContentType application/json -Body $contactBody
$campaignBody = @{
    name = 'Unisender Go live smoke'
    messageText = 'PackCall Unisender Go live smoke'
    selection = 'contactIds'
    contactIds = @($contact.id)
    channels = @('email')
    operators = @(@{ channel = 'email'; name = 'UnisenderGo' })
} | ConvertTo-Json -Depth 4
$campaign = Invoke-RestMethod "$api/api/campaigns" -Method Post -ContentType application/json -Body $campaignBody
Invoke-RestMethod "$api/api/campaigns/$($campaign.id)/start" -Method Post
Invoke-RestMethod "$api/api/campaigns/$($campaign.id)/deliveries"
docker @liveCompose logs packcall.worker
```

После обработки сверьте: одна доставка `Sent`, запись Worker
`UnisenderGo accepted delivery … with job ID …` с тем же идентификатором доставки, одно письмо
в ящике и запись об отправке в кабинете Unisender Go с тем же `job_id`. Сохраните идентификаторы
доставки PackCall и `job_id` провайдера как свидетельство сверки.

При потере ответа или таймауте остановите Worker пилота до recovery
(`docker @liveCompose stop packcall.worker`) и сначала сверьте отправку в кабинете: исход первой
попытки неизвестен. Повтор в пределах минуты отклоняется провайдером с кодом `1573`
(`UnisenderGoDuplicateException`) и не создаёт терминальную запись; после истечения окна повтор
может создать второе письмо. Решение о повторе после неизвестного исхода принимает мейнтейнер.

После проверки остановьте собственный проект: `docker @liveCompose down` (без `-v`, том сохраняется
для изучения). Не используйте глобальный prune.
