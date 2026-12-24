# Веб-панель PackCall

Статическая панель управления рассылками: два раздела «Кампании» и «Контакты»,
черновик отделён от запуска. Единственный источник данных и действий — действующий HTTP API
PackCall через прокси `/api/*`. У панели нет строки подключения БД, токенов, настроек
операторов и собственной серверной логики. Vue 3 и Pico CSS вендорены в `vendor/`
с фиксированными версиями (Vue 3.5.48, Pico 2.1.1); браузеру не нужна внешняя сеть.

Панель входит сервисом `packcall.ui` в оба файла развёртывания
([ADR 0010](../../docs/adr/0010-two-compose-files.md)): `docker-compose.test.yml`
и `docker-compose.prod.yml`. Отдельного файла подключения больше нет.

## Тестовый стенд и стабильные адреса

```bash
docker compose -f docker-compose.test.yml up -d --build
```

- панель: http://127.0.0.1:8081
- API: http://127.0.0.1:8080

Порты стабильные: не меняются при перезапуске стенда. Переменные `PACKCALL_API_PORT`
и `PACKCALL_UI_PORT` принимают число (свой порт) или `0` (случайный свободный порт,
удобно для параллельных стендов). Прямой доступ к API сохраняется: панель проксирует
`/api/*` в `packcall.api:8080` с сохранением префикса, метода, параметров, тела,
HTTP-статуса, Content-Type и Location.

## Отключение и повторное включение

```bash
docker compose -f docker-compose.test.yml stop packcall.ui
docker compose -f docker-compose.test.yml up -d --no-deps packcall.ui
```

Остановка закрывает только порт панели; API и остальные сервисы продолжают работать.
Повторный `up` возвращает панель по тому же стабильному адресу (в режиме портов `0`
выделяется новый эфемерный порт). Полное удаление стенда: `docker compose -f docker-compose.test.yml down --volumes`.

## Рабочий проект (prod)

```bash
docker compose --env-file docker-compose.env -f docker-compose.prod.yml up -d --build
```

`POSTGRES_PASSWORD` обязателен (шаблон реквизитов — `docker-compose.env`, скопируйте в `.env`).
В prod сети `edge` нет: панель подключена к обычной сети `default` вместе с Api.
Те же стабильные порты 8080/8081 и переменные `PACKCALL_API_PORT`/`PACKCALL_UI_PORT`.
Реальные отправки выполняет только Worker рабочего проекта по своим правилам.

## Visual Studio

`docker-compose.dcproj` использует базу `docker-compose.test.yml` и env-шаблон
`docker-compose.env`; `docker-compose.override.yml` — служебный файл отладки
(Development-окружение Api и loopback-порт БД), не файл развёртывания.
Панель входит в состав стенда и при запуске из VS.

## Проверки

Сквозная приёмка панели (изолированный test-стенд, эмуляторы, системный Chrome/Edge):
[`tests/acceptance/ui/README.md`](../../tests/acceptance/ui/README.md).
Контракт API: [`docs/api/README.md`](../../docs/api/README.md).
