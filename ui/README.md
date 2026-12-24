# Веб-панель PackCall

Отключаемая статическая панель управления рассылками: два раздела «Кампании» и «Контакты»,
черновик отделён от запуска. Единственный источник данных и действий — действующий HTTP API
PackCall через прокси `/api/*`. У панели нет строки подключения БД, токенов, настроек
операторов и собственной серверной логики. Vue 3 и Pico CSS вендорены в `ui/vendor/`
с фиксированными версиями (Vue 3.5.48, Pico 2.1.1); браузеру не нужна внешняя сеть.

Панель выключена по умолчанию. Существующие файлы Compose, порт API, правила CORS
 и запуск Visual Studio не меняются.

## Включение (тестовый стенд)

Добавьте `-f docker-compose.ui.yml` последним к явному списку файлов проекта.
Пример временного стенда с эмуляторами (из корня репозитория, Bash):

```bash
project=$(python -c 'import uuid; print("packcall-ui-" + uuid.uuid4().hex[:12])')

ui_compose() (
  DOCKER_REGISTRY="$project/" docker compose --env-file docker-compose.test-http.env \
    -p "$project" -f docker-compose.yml -f docker-compose.test.yml \
    -f docker-compose.test-http.yml -f docker-compose.test-telegram.yml \
    -f docker-compose.ui.yml "$@"
)

ui_compose up -d --build
```

Для уже поднятого проекта добавьте только панель, не пересоздавая остальные сервисы:

```bash
ui_compose up -d --no-deps packcall.ui
```

Адрес панели — эфемерный loopback-порт (как у prod API), поэтому одновременные
test и prod проекты не конфликтуют:

```bash
ui=$(ui_compose port packcall.ui 80) && echo "http://$ui"
api=$(ui_compose port packcall.api 8080) && echo "http://$api"
```

Прямой доступ к API сохраняется: панель проксирует `/api/*` в `packcall.api:8080`
с сохранением префикса, метода, параметров, тела, HTTP-статуса, Content-Type и Location.

## Отключение

Остановите панель с тем же именем проекта, файлом окружения и полным списком файлов,
включая UI:

```bash
ui_compose stop packcall.ui
```

Закрывается только порт UI; API и остальные сервисы продолжают работать.
Следующее развёртывание без `-f docker-compose.ui.yml` оставляет панель выключенной.
Одно исключение файла из команды не останавливает уже запущенный контейнер.
Полное удаление временного стенда: `ui_compose down --volumes`.

## Рабочий проект (prod)

В prod сети `edge` нет: панель подключается к сети API через `PACKCALL_UI_NETWORK=default`.
Без этой переменной Compose явно откажет (`undefined network edge`) — это безопасная
ошибка конфигурации, а не молчаливый обход изоляции.

```bash
PACKCALL_UI_NETWORK=default docker compose --env-file docker-compose.env \
  -p packcall-prod -f docker-compose.yml -f docker-compose.prod.yml \
  -f docker-compose.ui.yml up -d --no-deps packcall.ui
```

Приёмка prod ограничена проверкой конфигурации; реальные отправки выполняет только
Worker рабочего проекта по своим правилам.

## Visual Studio

`docker-compose.dcproj` и `launchSettings.json` не изменены: запуск `packcall-test-vs`
не включает UI-файл и сохраняет прежний набор сервисов и портов.

## Проверки

Сквозная приёмка панели (изолированный test-стенд, эмуляторы, системный Chrome/Edge):
[`tests/acceptance/ui/README.md`](../tests/acceptance/ui/README.md).
Контракт API: [`docs/api/README.md`](../docs/api/README.md).
