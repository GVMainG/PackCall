# Проверки v0.1.0-beta.6.0

- Этап [#139](https://github.com/GVMainG/PackCall/issues/139) включает изоляцию ботов [#160](https://github.com/GVMainG/PackCall/issues/160), подтверждение контакта [#161](https://github.com/GVMainG/PackCall/issues/161), состояние подписки [#162](https://github.com/GVMainG/PackCall/issues/162) и реальный приём [#163](https://github.com/GVMainG/PackCall/issues/163).
- Кандидат `e05a4719a9a6fdfd4ea349ab6d80377bcacd20c8`. Родитель `c693d4f0b355c21a7ed4038cf3259b11ad6ef024` соответствует beta.5.0.
- Диапазон dev `dcc612a4fef049658066babf171250ac6d66df74` → `a3641ad9f519e531fc8199e18cdb66a7ed2d56b9`. Дерево кандидата совпало с верхней границей диапазона.
- Проверки выполнены 1–2 января 2027 года. Windows 11, Python 3.14.5, .NET 10 в Docker, PostgreSQL `18.6-alpine3.24`, Docker Engine 29.8.2.

## Локальные проверки кандидата

| Проверка | Команда | Результат |
|---|---|---|
| Полный CI | `python scripts/ci/checks.py --output artifacts/ci/release-beta6-e05a471` | 132 Python tests + 101 subtests, 1060 .NET tests, 0 skipped; Release build и 4 образа с меткой SHA |
| Панель | `python tests/acceptance/ui/run.py` | 32 сценария, включая S28 с фильтром подписки; `run-20270102-000301` |
| Матрица Compose | `python tests/acceptance/operators/config_matrix.py` | PASS |
| Изоляция сети | `python tests/acceptance/operators/egress_isolation.py` | merged config, positive control, normal test и blocked egress — PASS |
| Prod Compose | `python tests/acceptance/operators/prod_compose.py` | PASS |
| OpenSpec | `openspec validate --all --strict` | 12 passed, 0 failed |

Реальная отправка #163 уже подтвердила `AcceptedByProvider`, `Sent` с одной попыткой и получение владельцем. Подробности: [отчёт](issue163-live-telegram.md). После неё реальных отправок не было; остальные проверки использовали эмуляторы.

## Обновление и откат

1. Опубликованный ZIP beta.5.0 скачан и проверен по `SHA256SUMS`. Создана историческая завершённая кампания с одной доставкой `Sent`.
2. API и Worker остановлены. Дамп `pg_dump -Fc` проверен через `pg_restore --list` и скопирован в служебное хранилище вне Git.
3. Комплект кандидата подготовлен `python scripts/ci/release.py prepare`. Миграция сохранила ID кампании, статус `Completed`, доставку `Sent` и добавила `TelegramRegistration` и `TelegramSubscription`.
4. Дамп восстановлен на отдельном томе beta.5.0 через `pg_restore --single-transaction --exit-on-error`. API подтвердил прежние кампанию и доставку. Таблицы beta.6.0 в восстановленной БД отсутствуют.
5. Оба rehearsal-проекта и их временные тома удалены.

## GitHub и отдельный Runner

- [Прогон test](https://github.com/GVMainG/PackCall/actions/runs/53199250315): исходники, публикация, digest и отдельный Runner — success.
- Runner `packcall-isolated-vm105-b6t`: migration/UI, `Sent / Sent`, запрет внешнего маршрута и восстановление Worker — passed. Очистка прошла, ВМ возвращена к `packcall-clean`.
- Digest комплекта: `sha256:d636bb0008905059a7c5980110d241c2c7cb52c3fd7f79e38cecc0e906fb6531`.
- [Прогон master](https://github.com/GVMainG/PackCall/actions/runs/53271122005): тот же комплект и digest — success.
- Runner `packcall-isolated-vm105-b6m`: migration/UI, `Sent / Sent`, запрет внешнего маршрута и восстановление Worker — passed. Нагрузка: 10 000 доставок за 53,578 секунды. Очистка прошла, ВМ возвращена к `packcall-clean`.
- `release.py promote` подтвердил fast-forward из beta.5.0 в кандидата. Владелец подтвердил продвижение и публикацию.

## Публикация

- [v0.1.0-beta.6.0](https://github.com/GVMainG/PackCall/releases/tag/v0.1.0-beta.6.0) опубликован как prerelease. Аннотированный тег `972e262403c954960d3141494d60ab080242cda4` разрешается в SHA кандидата.
- `master` и `test` указывают на `e05a4719a9a6fdfd4ea349ab6d80377bcacd20c8`.
- Выпуск содержит `packcall-v0.1.0-beta.6.0.zip` и `SHA256SUMS`. Скачанный ZIP проверен: `sha256:da4cd75737f5167b3273a35c1663ca424a94d16df02f7bf9ea2b420a8dc61df8`.
- Команда публикации: `python scripts/ci/release.py publish --commit e05a4719a9a6fdfd4ea349ab6d80377bcacd20c8 --tag v0.1.0-beta.6.0 --local-report artifacts/ci/release-beta6-e05a471/report.json --notes docs/releases/v0.1.0-beta.6.0.md --output <каталог-выпуска> --apply`.

[Заметки выпуска и порядок отката](../../releases/v0.1.0-beta.6.0.md)