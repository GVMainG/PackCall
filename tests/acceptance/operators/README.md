# Приёмка оператора

Worker передаёт в `IMessageSender.SendAsync(SendRequest, ct)` идентификаторы доставки, кампании и контакта, сохранённые канал и адрес, текст сообщения. HTTP email-адаптер преобразует этот запрос в `POST /v1/email/send` с полями `delivery_id`, `campaign_id`, `recipient_id`, `recipient_email`, `message_text` и `simulate_errors`. Email-адаптеры читают canonical `Operators:email:<Name>:SimulateErrors`; в Compose значение приходит из `TEST_SIMULATE_ERRORS`.

Все команды — из корня PackCall, Windows/PowerShell, Python 3.11+, .NET SDK 10, Docker Engine с Linux containers и Compose v2. Используйте только выделенные тестовые БД/проекты. `run.py` не запускает остальные файлы этой папки.

`run.py`, `config_matrix.py`, `egress_isolation.py` и `prod_compose.py` интерполируют Compose через нейтральный `tests/acceptance/operators/acceptance.env` (без `PACKCALL_ENVIRONMENT` и секретов), поэтому отрицательные проверки не зависят от рабочего `.env`. Развёртывание выполняют два самодостаточных файла ([ADR 0010](../../../docs/adr/0010-two-compose-files.md)): `docker-compose.test.yml` (полный стенд, 7 сервисов) и `docker-compose.prod.yml` (5 сервисов). Окружение зашито в файлы; тестовый стенд использует canonical-настройки `Operators:email:EmailMockAgnostic`/`EmailMockAgnosticHttp` и `Operators:telegram:telegram-bot` без `TEST_SENDER_MODE` и legacy `TEST_*` в environment хостов. Приёмочные проекты задают `PACKCALL_API_PORT=0`/`PACKCALL_UI_PORT=0` (случайные свободные порты вместо стабильных 8080/8081). Существующий `.env` с рабочими настройками не используйте и не перезаписывайте; для остальных сценариев создайте локальный `.env` с тестовыми значениями ниже.

```dotenv
DOCKER_REGISTRY=
POSTGRES_DB=packcall
POSTGRES_USER=packcall
POSTGRES_PASSWORD=packcall
TEST_SIMULATE_ERRORS=false
```

Подготовьте именно этот venv: `privacy.py` жёстко использует его `Scripts/python.exe`.

```powershell
$operatorVenv='_bmad-output/implementation-artifacts/story-11-1-test-email-operator/venv'
py -3.11 -m venv $operatorVenv
& "$operatorVenv/Scripts/Activate.ps1"
python -m pip install -r tests/acceptance/operators/requirements.txt
python -m pip install -r scripts/performance/requirements.txt
$env:PACKCALL_ENVIRONMENT='test'
$env:TEST_SIMULATE_ERRORS='false'
python tests/acceptance/operators/operator_contract.py
python tests/acceptance/operators/privacy.py
python tests/acceptance/operators/preflight.py --env-file tests/acceptance/operators/acceptance.env -p packcall-b11-config -f docker-compose.test.yml
```

Privacy запускает два локальных Uvicorn процесса и завершает их в finally; OUT уже создан venv. Preflight проверяет merged Compose configuration: test — ровно 7 сервисов, оба Email и Telegram включены, одинаковые открытые значения Api/Worker, допустимые bool/URL/timeout, healthy-зависимости обоих эмуляторов, internal default/edge (edge только у Api и Ui), стабильные loopback-порты API и панели, отсутствие legacy-переменных и секретов; prod — ровно 5 сервисов, Ui на default, токен только у Worker, выключенный Telegram с пустыми секретами допустим, включённый требует chat ID и токен. URL/таймаут HTTP Email по умолчанию ведут на `packcall.test-email-operator:8000`.

Сетевая изоляция test-отправки ([ADR 0009](../../../docs/adr/0009-environment-isolation.md), решение 4Б): default-сеть тестового Compose-проекта internal, поэтому Worker и эмуляторы не имеют внешнего маршрута. Docker не публикует порты на internal-сети, поэтому Api подключён ещё и к не-internal edge-сети проекта и остаётся доступным с хоста по published-порту (доставки Api не отправляет). `egress_isolation.py` доказывает изоляцию на свежем проекте с обоими эмуляторами: контрольный HTTP-приёмник на отдельной не-internal сети получает ноль запросов от Worker, наведённого на него после остановки email-эмулятора (доставки не Sent), положительный контроль снаружи достижим, merged config test/prod разделён (internal=true/false, отдельные тома, токен только у prod Worker). Запуск из корня: `python tests/acceptance/operators/egress_isolation.py`; свидетельства — в `_bmad-output/implementation-artifacts/story-84-7-egress-isolation/`. Harness самодостаточен и не требует предварительного `run.py`: `up --build` собирает образы api/worker/migrator/test-email-operator с локальными именами (`DOCKER_REGISTRY=` в acceptance.env); с хоста нужен доступ к registry для базовых образов. В finally harness выполняет `down` своего проекта без `-v` (контейнеры и сети default/edge удаляются, тома сохраняются), удаляет одноразовые приёмник/worker и контрольную сеть. SDK-контейнер `run.py` до старта подключается к обычному `bridge` ради внешнего NuGet restore; доступ к БД идёт через internal-сеть проекта.

Следующая последовательность описывает полную приёмку и её зависимости. `run.py` запускает .NET-тесты в одноразовом Linux SDK-контейнере в сети собственного Compose-проекта и сохраняет TRX в каталог прогона. Сначала прочитайте ограничения ниже; продолжайте к зависимому шагу только после успешного результата предыдущего.

```powershell
$env:PACKCALL_ENVIRONMENT='test'
python tests/acceptance/operators/run.py
# Требуются опубликованные образы packcallapi/packcallworker/packcallmigrator из успешного run.py:
python tests/acceptance/operators/config_matrix.py
python tests/acceptance/operators/precedence.py
python tests/acceptance/operators/prod_compose.py
# latest-run.txt оператора должен указывать на run со status=passed; HTTP контейнер сохранён:
python tests/acceptance/operators/retention.py
```

Для `late_http.py` и `shutdown.py` обязателен отдельный успешный W22 HTTP run именно в `OUT/w22-http`; они повторно запускают его сохранённые db/operator контейнеры. W22 выполняйте последовательно, затем verify с теми же переменными. Подробности, контрольный каталог и ownership — [coordination/README.md](../workers/coordination/README.md).

```powershell
$env:PACKCALL_ENVIRONMENT='test'
$env:TEST_SENDER_MODE='inprocess'
$env:W22_OUTPUT='_bmad-output/implementation-artifacts/story-11-1-test-email-operator/w22-inprocess'
python tests/acceptance/workers/coordination/run.py
python tests/acceptance/workers/coordination/verify.py
$env:TEST_SENDER_MODE='http'
$env:TEST_OPERATOR_URL='http://operator:8000'
$env:W22_OUTPUT='_bmad-output/implementation-artifacts/story-11-1-test-email-operator/w22-http'
python tests/acceptance/workers/coordination/run.py
python tests/acceptance/workers/coordination/verify.py
# Только после passed W22 HTTP; каждый сценарий меняет/очищает его тестовые таблицы:
python tests/acceptance/operators/late_http.py
python tests/acceptance/operators/shutdown.py
```

`late_http.py` создаёт `late-control` однократно: не повторяйте на том же run без отдельной подготовки. Оба сценария используют свежие контакты, email-каналы и согласованные снимки кампаний и доставок в выделенной БД W22, останавливают собственные worker/probe и db/operator в finally; volumes и stopped containers сохраняются. `retention.py` использует операторский latest run, не W22; перестановка этих проверок не заменяет их предусловия. HTTP-поля `recipient_id` и `recipient_email` и маршрут API `/api/recipients` сохраняются.

`run.py` удаляет legacy `TEST_*`/`TELEGRAM_*` и переопределения БД из окружения дочерней команды; Compose берёт открытые значения из `acceptance.env`, canonical-настройки — из test-файла. `run.py` проверяет один полный тестовый профиль, где оба Email и Telegram включены и каждый Email обрабатывает явную кампанию `EmailMockAgnostic`/`EmailMockAgnosticHttp`. Отрицательная проверка интерполяции требует отказа prod без `POSTGRES_PASSWORD` (окружение зашито в файлы, `PACKCALL_ENVIRONMENT` больше не интерполируется). `config_matrix.py` дополнительно сверяет CLI и реальные VS debug/release `.g.yml` из `obj/Docker` (база test-файл + служебный override; нормализуются debug-образы, тома, entrypoint; двойной публикации порта 8080 нет), prod config с выключенным Telegram и включённым через `TELEGRAM_ENABLED=true`. Маркер-сценарии `run.py` и `prod_compose.py` проверяют отказ чужого окружения, подтверждение `--confirm-environment` и два изолированных проекта.

Cleanup после изучения результатов: `run.py` и prod_compose останавливают собственные Compose проекты; остальные ресурсы остаются. Возьмите точные project/container names из `commands.jsonl`, `results.json`, `*-commands.jsonl`; не используйте глобальный prune. Для каждого операторского тестового проекта выполните `docker compose -p <saved-project> -f docker-compose.test.yml -f tests/acceptance/operators/compose.acceptance.yml down` (для prod-проекта используйте `-f docker-compose.prod.yml` без acceptance overlay). Для W22 сохраните его W22_CONTROL и выполните `docker compose -p <saved-w22-project> -f tests/acceptance/workers/coordination/compose.yml down`. Одноразовые alternate/changed-worker/delayed/late/shutdown контейнеры удаляйте отдельно только по точным именам из логов. `down` без `-v` сохраняет volumes; артефакты, venv и данные автоматически не удаляются.
