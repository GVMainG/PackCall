# ADR 0009 — Изоляция окружений: PACKCALL_ENVIRONMENT, маркер БД, два Compose-проекта

- **Статус:** принято (после 0.5)
- **Дата:** 2026-12-20
- **Связи:** AD-1, AD-3, ADR 0003, ADR 0008 · эпик 84 (этап 8.3) · E08-REQ-09, E08-REQ-10, E08-REQ-11, E08-REQ-12, E08-REQ-13 · INV-2, INV-3

## Контекст

Значение `PACKCALL_ENVIRONMENT=test` само по себе не исключало реальный вызов: переключатель
`TELEGRAM_SEND_MODE=live` работал даже в test-очереди, а окружение БД ничем не было подтверждено.
Рабочий Worker после перезапуска мог отправить накопленные тестовые сообщения через тот же ключ
Telegram. Решение владельца от 20.12.2026: маркер окружения в БД с явной командой подтверждения
для существующих БД; живая проверка с локальным `.env`.

## Решение

1. **Единственный источник режима — обязательный `PACKCALL_ENVIRONMENT=test|prod`.** Хостовый
   страж `PackCallEnvironment.Parse` подключается в Api/Worker/Migrator до DI: пустое или
   неизвестное значение запрещает запуск с сообщением, называющим ключ и допустимые значения.
   `TELEGRAM_SEND_MODE` упраздняется: присутствие любого значения (включая `disabled`/`live`)
   запрещает запуск с подсказкой перехода на `PACKCALL_ENVIRONMENT` и
   `Operators:telegram-bot:Enabled`. Переходный `TEST_SENDER_MODE=inprocess|http` сохраняется
   для прямого запуска хостов и unit-тестов; Compose-профили его не используют, в prod он
   запрещён.
2. **Окружение определяет транспорт каждого включённого модуля.** Контракт `IOperatorModule`
   объявляет `SupportedEnvironments`; оркестратор отклоняет включённый модуль вне его окружения
   с именем ключа `channel/name`. Тестовые Email-модули (`EmailMockAgnostic`,
   `EmailMockAgnosticHttp`) разрешены только в test. Telegram разрешён в test и prod: test —
   fake-правила (запрет токена и внешнего URL, путь `botpackcall-fake`), prod — live-правила
   (официальный Bot API, один разрешённый чат, токен). Включение Telegram — только
   `Operators:telegram:telegram-bot:Enabled` (в Compose — `Operators__telegram__telegram-bot__Enabled`),
   без legacy-fallback; короткий псевдоним `Operators:telegram-bot:Enabled` сохраняется только для
   прямого запуска хостов вне Compose. В prod Worker проверяет токен через
   `getMe` при подготовке отправителей после проверки схемы и маркера БД (`SchemaGate`), до
   первого захвата доставок и recovery; регистрация зависимостей модуля в DI сетевых вызовов
   не выполняет. Api токен не получает и `getMe` не вызывает (availability-маркер).
3. **Окружение БД закрепляется маркером.** Служебная таблица `packcall_environment`
   (`environment` text PK, `bound_at` timestamptz), одна строка; пишет только Migrator.
   Свежая БД (нет применённых миграций) — миграции и маркер автоматически. Существующая БД без
   маркера — отказ без изменений до явной команды `--confirm-environment=<env>` (key=value,
   совместимо с AddCommandLine); подтверждение должно совпадать с окружением хоста. Маркер есть
   и совпадает — миграции применяются. Несовпадение маркера — отказ всегда, автоматического
   перевешивания нет. `SchemaGate` после сверки схемы читает маркер и сверяет с
   `PACKCALL_ENVIRONMENT`; отсутствие или несовпадение — немедленный отказ с видимой причиной
   до доступа к очереди (гейт read-only).
4. **Два изолированных Compose-проекта.** Базовый YAML-якорь отдаёт всем трём хостам только
   `PACKCALL_ENVIRONMENT` и строку подключения. Тестовый проект `packcall-test`
   (`docker-compose.test.yml`) задаёт test-окружение, internal default и edge только у Api,
   а canonical-настройки `Operators:email:EmailMockAgnostic` (`Enabled=true`, `SimulateErrors`)
   передаёт Api/Worker; Migrator получает только `PACKCALL_ENVIRONMENT` из overlay.
   `docker-compose.test-http.yml` явно включает `Operators:email:EmailMockAgnosticHttp`
   с открытыми `Url`/`TimeoutSeconds`/`SimulateErrors` и эмулятором
   `packcall.test-email-operator`, `docker-compose.test-telegram.yml` — canonical Telegram
   `Enabled=true`, адрес `packcall.test-telegram` и его healthy-зависимость; эмулятор знает
   только `/botpackcall-fake/sendMessage` и `/healthz`, `getMe` в test не требуется.
   `TEST_SENDER_MODE` и legacy `TEST_*` в host environment не передаются; при двух включённых
   Email кампания указывает оператора явно. Visual Studio (`docker-compose.dcproj`) использует
   env-файл `docker-compose.test-http.env`, имя проекта `packcall-test-vs` и порядок
   дополнительных файлов `test → test-http → test-telegram`; автоматически добавляемые
   `docker-compose.override.yml` и `.g.yml` отличаются debug-образами, томами, entrypoint и
   фиксированным портом, а operator-настройки, сети, healthy-зависимости и loopback-публикация
   API совпадают с CLI. Рабочий проект `packcall-prod` (`docker-compose.prod.yml`) по умолчанию
   содержит только prod-окружение, Api на loopback, обычную (не internal) сеть default и
   отдельный том; операторы выключены, токен и chat ID не требуются. Live Telegram включает
   отдельный `docker-compose.prod-telegram.yml`: canonical `Enabled=true` и
   `TELEGRAM_TEST_CHAT_ID` — у Api/Worker, `TELEGRAM_BOT_TOKEN` через обязательную интерполяцию —
   только у Worker. Без обязательного токена или chat ID включённый Worker завершается до
   захвата. Рабочий профиль запускается явными `-f` (`docker-compose.override.yml` не
   подмешивается), отдельным именем проекта и томом. `docker-compose.telegram-live.yml` удалён,
   его роль переехала в prod-проект с явным telegram-overlay.
5. **Сетевая изоляция тестовой отправки (решение 4Б ревью эпика, этап 8.7).** Сеть тестового
   Compose-проекта объявлена internal (`networks: default: internal: true` в
   `docker-compose.test.yml`): отправочные сервисы, эмуляторы и harness-контейнеры на
   `project_default` не имеют внешнего маршрута, исходящий трафик test-отправки не выходит
   за пределы тестовой сети. Prod-проект явно не internal (`docker-compose.prod.yml`) —
   реальный Bot API доступен только там; тома разделены именами проектов. Docker не публикует
   порты контейнера на internal-сети, поэтому Api дополнительно подключён к не-internal
   edge-сети тестового проекта: published-порт доступен с хоста, а отправку доставок Api
   не выполняет (INV-3 касается Worker). SDK-контейнер
   `tests/acceptance/operators/run.py` создаётся на internal-сети (доступ к БД) и до старта
   подключается к обычному `bridge` для внешнего NuGet restore. Блокировка egress доказывается
   `tests/acceptance/operators/egress_isolation.py`: контрольный HTTP-приёмник вне тестовой
   сети получает ноль запросов от Worker при достижимом положительном контроле снаружи.

## Следствия и ограничения

- Матрица режимов Telegram ADR 0003 (`TELEGRAM_SEND_MODE`) заменяется этим решением после 0.5;
  профиль 1M, гарантии захвата/закрепления/recovery и схема доставок не меняются (INV-1).
- INV-2: маршрут кампании стабилен, автоматической замены провайдера нет; недоступность
  эмулятора не переключает транспорт на реальный API.
- INV-3: Worker обрабатывает только очередь своего окружения через разрешённый транспорт;
  ошибочное подключение к чужой БД останавливается до изменения первой записи.
- Секреты только из env, не в Git/логах/артефактах/ответах; тексты ошибок конфигурации формата
  `{key}: invalid or missing configuration.` и безопасные коды Telegram сохраняются;
  `AllowAutoRedirect=false` транспорта не ослабляется.
- Выключенный модуль не валидирует свою конфигурацию (ADR 0008): запреты токена/внешнего URL
  в test применяются включённым Telegram-модулем.
- Исторические evidence/artifacts не переписываются; существующие БД закрепляются явной
  командой владельца.
- Сетевая гарантия действует для тестового Compose-проекта; прямой запуск Worker из IDE
  вне этой гарантии (решение 4Б). Остановка эмулятора и адрес вне сети сами по себе
  блокировку не гарантировали — теперь её обеспечивает internal-сеть.
- Готовность Worker проверяется hosted-гейтом после `SchemaGate` и до `DeliveryWorker`:
  для каждой включённой пары в отдельной области DI вызывается необязательный keyed
  `IWorkerOperatorInitializer.PrepareAsync`, затем материализуется `IMessageSender` по точному
  ключу пары и требуется ровно один экземпляр. Ноль, дубль или ошибка фабрики/зависимости
  отклоняют старт до первого захвата и recovery; `ValidateScopes=true` отвергает singleton,
  захвативший scoped-зависимость.

## Рассмотренные альтернативы

- **Выбор режима по наличию токена, `DOTNET_ENVIRONMENT` или доступности сети** — небезопасно,
  не фиксирует окружение явно; отклонено.
- **Автоматическое перевешивание маркера при несовпадении** — риск живой отправки тестовых
  сообщений; отклонено в пользу явного подтверждения и постоянного отказа при несовпадении.
- **Один Compose-проект с профилями** — риск смешения томов и очередей test/prod; отклонено
  в пользу двух изолированных проектов.

## Трассировка

E08-REQ-09 (страж окружения и упразднение переключателя), E08-REQ-10 (только эмуляторы в test),
E08-REQ-11 (getMe до захвата и разрешённый чат), E08-REQ-12 (запрет тестовых модулей в prod и
секретов в test), E08-REQ-13 (маркер БД и подтверждение), INV-2, INV-3. Документ — вход для
этапов 8.4–8.6 эпика 84; сетевая изоляция (пункт 5) добавлена этапом 8.7 по решению 4Б ревью.
