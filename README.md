# PackCall

Система массовой рассылки кампаний. Мейнтейнер создаёт кампанию с сообщением, Worker захватывает
доставки пакетами и отправляет их через оператор канала, фиксируя результат и журнал; гарантии
жизненного цикла (захват, закрепление, пауза, recovery, завершение) описаны в
[`docs/guarantees.md`](docs/guarantees.md), доказательства — в [`docs/EVIDENCE.md`](docs/EVIDENCE.md).

Границы сборок: `PackCall.Core` хранит контракты каналов и операторов, `PackCall.Operators` —
обнаружение модулей, настройки, транспорт, отправителей и политику квот, `PackCall.Infrastructure` —
EF Core, PostgreSQL, репозитории, журнал и хранение квоты. `Operators` и `Infrastructure`
ссылаются только на Core. API строит каталог маршрутов без отправителей и клиентов, Worker
подключает зависимости включённых модулей и проверяет готовность маршрута до захвата;
Migrator публикуется через одну ссылку на Infrastructure. Как добавить канал или оператор без
правок общего кода и почему образец не входит в продукт — в
[инструкции расширения](samples/probe-channel/README.md). Результаты проверок, замер 50 000
HTTP-доставок и стоимость архитектуры эпика 98 —
[evidence](docs/evidence/epic98/README.md), решения —
[ADR 0008](docs/adr/0008-modular-operators.md) и [ADR 0009](docs/adr/0009-environment-isolation.md).

API контактов позволяет создавать, читать и заменять адреса email и Telegram.
Список каналов доступен в `GET /api/channels`. Настройки оператора лежат в канонической
секции `Operators:<канал>:<оператор>`: каждый модуль читает только свой срез, поэтому
одноимённые операторы разных каналов независимы. Секции `Operators:EmailMockAgnostic`,
`Operators:EmailMockAgnosticHttp` и `Operators:telegram-bot` — совместимые псевдонимы только
соответствующих встроенных пар, а не общее правило для новых каналов. Коллизии канонических
путей без учёта регистра и противоречивые значения длинной и короткой секций останавливают
запуск до описания модулей с `PackCallConfigurationException`, называя ключи без значений.
Единственный источник режима отправки — обязательный `PACKCALL_ENVIRONMENT=test|prod`
([ADR 0009](docs/adr/0009-environment-isolation.md)): в test работают только эмуляторы,
в prod — реальный транспорт включённых модулей. Адаптер Email отдельно читает переходные
`TEST_SENDER_MODE` (`inprocess` или `http`) и остальные `TEST_*`: явная секция важнее
переходного значения, отсутствующие параметры берутся из `TEST_*`, а в prod тестовый Email
и любой `TEST_SENDER_MODE` запрещены.
Compose-профили и Visual Studio передают только canonical-секции `Operators:<канал>:<оператор>`
и не используют `TEST_SENDER_MODE`/`TEST_*`; переходные значения остаются для прямого запуска
хостов и unit-тестов.
API строит только каталог известных и включённых маршрутов операторов (`AddOperatorCatalog`)
и не регистрирует отправителей и провайдерские клиенты, не читает токены. Зависимости
включённых модулей подключает Worker (`AddWorkerOperatorsAsync` и `RegisterWorkerAsync`);
ключи `email/EmailMockAgnostic`, `email/EmailMockAgnosticHttp`, `telegram/telegram-bot`
и переходные канальные ключи по `TEST_SENDER_MODE` сохраняются.
Чтобы сохранить выбор при создании кампании, передайте в поле `operators` массив пар,
например `[{"channel":"email","name":"EmailMockAgnostic"}]`. Без явного выбора единственный включённый
оператор канала закрепляется при первом успешном `start`. Ноль включённых операторов
допускает черновик, а `start` возвращает `409`. Выключенная закреплённая пара также даёт
`409`. Если для канала без выбора доступно несколько операторов, создание или запуск
возвращает `400`. Worker передаёт сохранённый снимок адреса оператору по закреплённой паре.

Для старых активных Email-доставок с `operator = NULL` задайте исходное значение
`TEST_SENDER_MODE` (`inprocess` для `EmailMockAgnostic` или `http` для `EmailMockAgnosticHttp`).
Оно даёт канальный ключ `email` соответствующему включённому модулю. После отправки
ключи маршрута и доставки остаются равными `NULL`. При неизвестном исходном режиме
удалите `TEST_SENDER_MODE` из конфигурации. Без режима или при выключенном исходном
модуле доставки остаются в `Waiting`. Сохраняйте один и тот же исторический режим у всех
Worker одной очереди при смене конфигурации и перезапусках.

Worker один раз при запуске строит готовые группы из включённого каталога. Пара готова, если
маршрут включён, для её `OperatorKey` зарегистрирован отправитель и, если модуль публикует
keyed-маркер `IOperatorReadiness`, маркер сообщает о готовности. Общий набор объединяет все
готовые пары с `RequiresIsolation = false`; каждая готовая пара с `RequiresIsolation = true`
образует отдельную группу, упорядоченную по каналу и имени. Telegram объявляет
`RequiresIsolation = true` и публикует keyed-маркер готовности после подготовки, поэтому
Worker и доступность не проверяют имя канала.

При `Parallelism = 1` единственный цикл получает объединение всех готовых пар. При
`Parallelism > 1` общий набор сохраняет оставшиеся циклы после выделения изолированным по
одному; при нехватке циклов последний цикл остаётся за общим, а первые делят изолированные
группы по модулю. Без общего набора все циклы детерминированно распределяются между
изолированными группами. Цикл с несколькими группами хранит локальный курсор: после каждой
пачки переходит к следующей группе, пустой захват пропускает сразу и выдерживает `IdleDelay`
только после полного пустого обхода. Каждая попытка захвата и обработки получает свою
область DI; восстановление просроченных закреплений идёт отдельным циклом со своей областью.
Фильтр по разрешённому набору применяется в запросе до `LIMIT`; пустой набор запрещает захват.
Legacy-доставки с `operator = NULL` обслуживает только набор, содержащий пару-владельца
зарегистрированного канального ключа при готовности пары владельца.

Домен контактов принимает непустой набор с одним адресом на канал. Email хранится без
крайних пробелов и в нижнем регистре, Telegram chat ID — как ненулевое целое Int64 в
десятичной форме. Адрес уникален в пределах канала. Замена набора применяется целиком
и сохраняет снимки сформированных доставок.

Для демо без токена используйте [смешанную кампанию с тестовым email и Telegram fake](docs/evidence/beta4/offline-demo-sm4.md#повторить-один-сценарий).
Для интеграционных проверок доступна [локальная приёмка Telegram](tests/acceptance/telegram/README.md).
Worker, использующие одну PostgreSQL, делят квоту Telegram по ID бота.
Подтверждённый `429` с `retry_after` ставит бота на общую паузу и откладывает повтор доставки.
См. [контракт API контактов](docs/api/README.md#api-контактов).
См. [контракт каналов кампании](docs/api/README.md#каналы-кампании).
См. [решения по модели контактов и снимкам](docs/adr/0001-contact-model-selection-snapshot.md).

Внутренняя операция `CampaignService.CreateCampaignSnapshotAsync` сохраняет кампанию в `Forming`,
выбранные контакты и каналы одной транзакцией. Выборка `all` включает контакты без адреса в
выбранных каналах. В явной выборке повторы ID сворачиваются, отсутствующий ID откатывает запись.
`CampaignService.FormDeliveriesFromSnapshotAsync` сохраняет ожидающие доставки для выбранных пар
«контакт × канал», у которых есть адрес на момент формирования, и возвращает число доставок.
Обе операции — внутренние методы `CampaignService`, не входящие в интерфейс `ICampaignService`.
Вызов рассчитан на однократное формирование. Повторная вставка существующей пары отклоняется целиком.
`ICampaignService.CreateCampaignAsync` выполняет обе операции
синхронно и переводит кампанию в `Draft` после записи доставок. Пока сохраняется `Forming`,
кампания доступна для чтения, запуск возвращает `409`. При ошибке или отмене до публикации
сервис пытается удалить кампанию, её снимок и доставки. Если удаление завершается ошибкой,
кампания остаётся в `Forming` и воркер не захватывает её доставки.
Детали кампании показывают итоги формирования по сохранённым данным.
`POST /api/campaigns` принимает `name`, `messageText`, явную выборку
`selection` (`all` или `contactIds`) и непустой массив `channels` (`email`,
`telegram`). В режиме `contactIds` передайте непустой массив UUID в поле
`contactIds`. Запрос возвращает `201 Created` и `Location` после перехода
в `Draft`, в том числе при нуле доставок. При отсутствии `selection` или
`channels` API возвращает `400`.

Историческую кампанию с пустым снимком каналов можно запустить.
Повторный запуск в `InProgress` сохраняет
`startedAt`. После паузы `resume` продолжает существующие доставки с прежними ID
и датой запуска. Если при запуске или возобновлении нет доставок в `Waiting`
и `InProgress`, ответ сразу содержит `Completed`, `startedAt` и `completedAt`.
Исторические доставки без адреса учитываются по своему статусу. Повторный запуск
в `Completed` возвращает `409`.

При старте и затем каждые `RecoveryInterval` Worker завершает кампании в
`InProgress`, если у них больше нет доставок в `Waiting` и `InProgress`.
Это восстанавливает завершение кампании после сбоя между записью последнего
результата и обновлением кампании. Сверка сохраняет `startedAt`, записывает
`completedAt` один раз и не затрагивает доставки, оператор и журнал.

Удаление из `InProgress` или `Paused` возвращает `409`. В остальных статусах
ответ `204` подтверждает удаление кампании, её снимка и доставок. Записи журнала
сохраняются. Запрос к отсутствующей кампании возвращает `404`.

## Требования к стенду

- .NET SDK 10 (target `net10.0`)
- Docker Engine (Linux containers) + Compose v2
- Python 3.11+ (для приёмки и offline-инструментов)
- PostgreSQL 18 (для интеграционных тестов)

## Быстрый старт (Compose)

Выполните из корня репозитория в Bash с `curl` 7.76 или новее и Python 3.11+.
Для проверки создаётся отдельный Compose-проект
с чистым томом PostgreSQL. Тестовый стенд поднимается одним самодостаточным файлом
`docker-compose.test.yml` (окружение `test`, оба Email-оператора и Telegram fake,
веб-панель; имитация отказов выключена). Env-файл не нужен.

```bash
unset api
project=$(python -c 'import uuid; print("packcall-smoke-" + uuid.uuid4().hex[:12])') || project=

smoke_compose() (
  unset POSTGRES_DB POSTGRES_USER POSTGRES_PASSWORD TEST_SIMULATE_ERRORS
  DOCKER_REGISTRY=packcall-quickstart/ PACKCALL_API_PORT=0 PACKCALL_UI_PORT=0 \
    docker compose --env-file docker-compose.env \
      -p "${project:?Имя тестового Compose-проекта не создано}" -f docker-compose.test.yml -f - "$@" <<'YAML'
services:
  packcall.api:
    environment:
      ASPNETCORE_ENVIRONMENT: Development
YAML
)

smoke_compose up -d --build &&
  smoke_compose ps --all &&
  address=$(smoke_compose port packcall.api 8080) &&
  curl --fail-with-body -sS --retry 30 --retry-delay 1 --retry-all-errors --max-time 3 \
    "http://${address:?Порт API не опубликован}/api/contacts?pageSize=1" &&
  api="http://$address"
```

В `ps --all` ожидается `Exited (0)` у `packcall.migrator`. Он применяет миграции
после готовности БД. API и Worker ждут его успешного завершения. После ответа
списка контактов создайте контакт и прочитайте его по возвращённому `Location`.

```bash
created=$(curl --fail-with-body -sS -i -H 'Content-Type: application/json' \
  --data '{"displayName":"Compose smoke","channels":[{"channel":"email","address":"compose-smoke@example.test"}]}' \
  "${api:?Сначала дождитесь готовности API}/api/contacts") &&
  printf '%s\n' "$created" &&
  location=$(printf '%s\n' "$created" | awk 'tolower($1) == "location:" { sub(/\r$/, "", $2); print $2 }') &&
  curl --fail-with-body -sS -i "${location:?В ответе создания отсутствует Location}"
```

Ожидаются `201 Created` и `200 OK` с одинаковыми `id` и `compose-smoke@example.test`.
При ошибке проверьте `smoke_compose logs packcall.migrator packcall.api`. После проверки
удалите стенд вместе с его временным томом командой `smoke_compose down --volumes`.

Явные `-f` и `--env-file` позволяют выполнить сценарий при существующем рабочем
`.env`. API доступен с хоста на автоматически выделенном порту `127.0.0.1`
(`PACKCALL_API_PORT=0`), БД доступна сервисам проекта на `packcall.db:5432`.
Обычный запуск `docker compose -f docker-compose.test.yml up -d --build` без
переопределений публикует API на стабильном `127.0.0.1:8080` и панель на
`127.0.0.1:8081`; порты не меняются при перезапуске. Стенд содержит оба Email-модуля,
поэтому кампания с email явно выбирает оператора (`operators`: `EmailMockAgnostic`
или `EmailMockAgnosticHttp`); в панели выбор выполняется листбоксом.
`docker-compose.override.yml` — служебный файл отладки Visual Studio
(Development-окружение Api и порт БД), не файл развёртывания.

Веб-панель управления рассылками входит сервисом `packcall.ui` в оба compose-файла:
статический интерфейс на отдельном loopback-порту работает только через действующий
HTTP API (прокси `/api/*`). Команды остановки/повторного включения и prod-варианта —
в [`src/PackCall.Ui/README.md`](src/PackCall.Ui/README.md).

Для локальных секретов скопируйте `docker-compose.env` (комментированный шаблон) в `.env` в корне проекта
и заполните нужные переменные. Git и сборка Docker исключают `.env`. Compose
читает его по умолчанию и передаёт сервисам переменные, перечисленные в их
конфигурации. При запуске через `dotnet` переменные задаются в окружении процесса.
Для явного реального Test-бота настройте `TELEGRAM_TEST_BOT_TOKEN` и подключите
`docker-compose.test-live.yml`. Для prod используется отдельный `TELEGRAM_BOT_TOKEN`.
[Настройка и проверка Telegram](tests/acceptance/telegram/README.md).
Рабочий профиль `docker-compose.prod.yml` по умолчанию запускается с выключенным Telegram
и не требует его реквизитов (обязателен только `POSTGRES_PASSWORD`); живая отправка
включается переключателем `TELEGRAM_ENABLED=true` в `.env` изолированного prod-проекта.
Более полный перечень проверок —
[`tests/README.md`](tests/README.md); зависимости Python (`jsonschema`, `pytest`) —
[`scripts/performance/requirements.txt`](scripts/performance/requirements.txt).

## Окружения test и prod

`PACKCALL_ENVIRONMENT` обязателен и принимает только `test` или `prod`; пустое или неизвестное
значение запрещает запуск. Старый переключатель `TELEGRAM_SEND_MODE` упразднён: его присутствие
останавливает запуск с подсказкой перехода на `PACKCALL_ENVIRONMENT` и
`Operators:telegram-bot:Enabled`. Тестовые Email-модули в prod запрещены. Fake Telegram
запрещает реальный токен и внешний Bot API; реальный Test использует отдельный маршрут и override.

Два изолированных базовых Compose-файла ([ADR 0010](docs/adr/0010-two-compose-files.md))
используют отдельные имена проектов и тома:

- тестовый: `-f docker-compose.test.yml` — полный стенд из 7 сервисов (db, migrator, api,
  worker, оба эмулятора, панель). Файл задаёт `PACKCALL_ENVIRONMENT=test`, canonical-настройки
  обоих Email `Operators:email:EmailMockAgnostic`/`EmailMockAgnosticHttp` и Telegram
  `Operators:telegram:telegram-bot` обоим хостам. Worker проверяет Telegram в фоне после запуска.
  Реальный Test-бот включается только вторым файлом `-f docker-compose.test-live.yml`.
  Его маршрут `telegram/telegram-bot-live` соседствует с fake на той же БД.
  `TELEGRAM_TEST_BOT_TOKEN` получает только Worker, который дополнительно подключается к edge.
  Без этого override Worker остаётся только во internal default и не получает реальных секретов.
  Для подтверждения подписки Worker запрашивает email, отправляет одноразовый код по SMTP
  и принимает его в исходном диалоге. `/stop` отзывает подписку на текущего бота,
  повторный `/start` возобновляет её. Live Worker проверяет её перед каждой новой попыткой.
  Настройки `TELEGRAM_SMTP_*` также получает только Worker.
  Worker и эмуляторы подключены только к internal default, Api и
  панель дополнительно к edge и публикуются на стабильных loopback-портах
  `127.0.0.1:8080` (API) и `127.0.0.1:8081` (панель); `PACKCALL_API_PORT`/`PACKCALL_UI_PORT`
  принимают число или `0` (случайный свободный порт). Visual Studio
  ([docker-compose.dcproj](docker-compose.dcproj)) использует базу `docker-compose.test.yml`,
  env-шаблон `docker-compose.env` и имя проекта `packcall-test-vs`; сгенерированные `.g.yml`
  и служебный override дают законные отличия debug-образов, томов и entrypoint, а
  operator-настройки, сети, healthy-зависимости и loopback-публикации совпадают с CLI;
- рабочий: `-f docker-compose.prod.yml` явными `-f` (`docker-compose.override.yml` не
  подмешивается) — 5 сервисов (db, migrator, api, worker, панель). Проект `packcall-prod`
  использует `PACKCALL_ENVIRONMENT=prod`, обычную (не internal) сеть default, те же
  стабильные loopback-порты и отдельный том; `POSTGRES_PASSWORD` обязателен. Telegram
  по умолчанию выключен (`TELEGRAM_ENABLED=false`), токен не требуется.
  Переключатель `TELEGRAM_ENABLED=true` включает live Telegram: canonical `Enabled=true` и
  `TELEGRAM_BOT_TOKEN` получает только Worker. Чаты не ограничиваются одним значением.
  Регистрация подписчика использует `getUpdates` и служебное SMTP-письмо, не массовую рассылку.
  Без токена включённый Worker завершается до захвата (валидация приложения);
  Worker проверяет токен в фоне через `getMe` после проверки схемы и маркера БД.
  Успешная проверка открывает захват Telegram.

Worker проверяет схему, маркер окружения и локальные настройки. После этих проверок он запускает
восстановление очереди и обработку доступных маршрутов. При временной недоступности Telegram Worker
повторяет `getMe` в фоне. Ошибка окружения останавливает запуск. Подтверждённое отклонение токена
блокирует только маршрут Telegram. [Настройка Telegram](tests/acceptance/telegram/README.md)

Окружение БД закрепляется маркером в таблице `packcall_environment`: свежая БД получает маркер
автоматически при миграции; существующая БД без маркера требует явного подтверждения
`dotnet run --project src/PackCall.Migrator -- --confirm-environment=<env>` (или тот же флаг
у контейнера Migrator). Подтверждение действует только на текущий запуск Migrator и читается
только из его аргументов; значение `confirm-environment` из переменных окружения или файлов
`appsettings*.json` не принимается. Повторный запуск в уже привязанном окружении не требует
аргумента. Отсутствие маркера, несколько строк в `packcall_environment` или несовпадение
маркера с окружением хоста всегда останавливают запуск хостов до доступа к очереди;
автоматического перевешивания нет. См.
[ADR 0009](docs/adr/0009-environment-isolation.md).

## Обновление с beta.2 до beta.3

Остановите API и Worker beta.2, используя имя и файлы Compose старого проекта.
Из корня исходников beta.3 выполните в Bash. При первом запуске выберите
свободное имя проекта, например `packcall-beta3`. Убедитесь, что этого имени
нет в `docker compose ls --all` и тома `packcall-beta3_packcall-postgres-data`
нет в `docker volume ls`. Выберите свободный порт, например `18083`, и
используйте выбранное имя и порт для последующих запусков.

```bash
project=packcall-beta3
port=18083

beta3_compose() (
  unset POSTGRES_DB POSTGRES_USER POSTGRES_PASSWORD TEST_SIMULATE_ERRORS
  DOCKER_REGISTRY="$project/" PACKCALL_API_PORT="$port" PACKCALL_UI_PORT=0 \
    docker compose --env-file docker-compose.env -p "$project" -f docker-compose.test.yml "$@"
)

beta3_compose up -d --build &&
  beta3_compose ps --all &&
  curl --fail-with-body -sS --retry 30 --retry-delay 1 --retry-all-errors --max-time 3 \
    "http://127.0.0.1:$port/api/contacts?pageSize=1"
```

Первый запуск создаёт пустой том. Migrator применяет миграции и завершается
с кодом 0, после чего запускаются API и Worker. API доступен на
`http://127.0.0.1:18083`, PostgreSQL доступен сервисам проекта внутри Docker.
Проверка списка контактов выполняет только чтение. Для повторного запуска
выполните тот же блок, а для остановки с сохранением данных используйте
`beta3_compose stop`. Быстрый старт выше предназначен для временного стенда.
[Проверка отправки тестовой кампании](docs/evidence/beta3/release-readiness.md#чистый-compose).

Данные beta.2 в новую базу не переносятся. Старый том остаётся у владельца.
Сохраните его отдельно и используйте исходные
настройки beta.2, если потребуется снова открыть прежнюю установку. Гарантия
переноса распространяется на данные, созданные в 1.0 и позднее, при последующих
поддерживаемых обновлениях.
Политика обновления и история репетиции переноса описаны в [ADR 0002](docs/adr/0002-legacy-migration-api-evolution.md).

## Структура и ссылки

- [`docs/architecture/`](docs/architecture/) — компоненты, модель данных, потоки, решения as-is.
- [`docs/guarantees.md`](docs/guarantees.md) — матрица «гарантия → проверка → команда».
- [`docs/EVIDENCE.md`](docs/EVIDENCE.md) — правила доказательств и evidence по тегам.
- [`docs/adr/`](docs/adr/) — архитектурные решения (ADR 0001–0010).
- [`docs/HISTORY.md`](docs/HISTORY.md) — история развития проекта и контекст принятых решений.
- [`docs/api/openapi.v1.json`](docs/api/openapi.v1.json) — контракт API (baseline).
- [`src/PackCall.Ui/README.md`](src/PackCall.Ui/README.md) — веб-панель: адреса, остановка, проверки.

### Локальное планирование OpenSpec

Действующие требования находятся в [`openspec/specs/`](openspec/specs/), согласованные изменения — в [`openspec/changes/`](openspec/changes/). Предложения ссылаются на существующие [GitHub Issues](https://github.com/GVMainG/PackCall/issues), где ведутся статусы и зависимости.

CLI установлен внутри репозитория. Для новой копии нужен Node.js 22.20 или новее. Выполните эти команды из корня PackCall в PowerShell.

```powershell
npm ci --prefix .tools/openspec
$openspec = '.\.tools\openspec\node_modules\.bin\openspec.cmd'
& $openspec init . --tools codex --scope project --language ru --profile core --no-animation --no-copilot-cloud
& $openspec list
& $openspec validate --all --strict
```

### Serena MCP в Codex

В этой рабочей копии Serena 2.1.0 подключается только для PackCall через локальный `.codex/config.toml`. Настройки Serena для C# хранятся в `.serena/project.yml`. Оба файла исключены из Git. Для запуска нужен `uvx` в `PATH`. Открой новый сеанс Codex из доверенного корня PackCall. При первом запуске `uvx` скачает Serena и при необходимости Python 3.13.

## Локальные проверки

Перед тегом проведите проверки из чистой копии целевого коммита. Установите Git,
.NET SDK 10, Python 3.11 или новее и Docker Engine с Linux-контейнерами.
Установите зависимости Python один раз в выбранном окружении.

```bash
python -m pip install -r scripts/performance/requirements.txt
python scripts/ci/checks.py
```

Для отдельного шага укажите режим в команде `python scripts/ci/checks.py <режим>`.

| Режим | Что проверяет |
|---|---|
| `quick` | UTF-8 и тесты инструментов Python |
| `build` | Сборка решения .NET в Release |
| `test` | Миграции и все .NET-тесты с отдельной PostgreSQL в Docker |
| `images` | Сборка образов API, Worker, Migrator и эмулятора Email |
| `verify-images --image <образ@sha256:digest>` | Загрузка готового образа по digest и сверка SHA в его метке. Повторите `--image` для каждого образа |

Полный прогон выполняет `quick`, `build`, `test` и `images` по порядку.
При ошибке или пропуске обязательного теста команда завершится с ненулевым кодом.
Каталог `artifacts/ci/` содержит результаты каждого прогона. Для конкретного
нового каталога укажите `--output`. В нём сохраняются `report.json`,
`python.xml` и `postgres/full.trx` для выполненных проверок.
Порядок допуска к тегу описан в [правилах выпуска](docs/releases/README.md).
