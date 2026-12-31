# Проверки v0.1.0-beta.5.0

- Этап [#138](https://github.com/GVMainG/PackCall/issues/138) включает квоты и Stars [#157](https://github.com/GVMainG/PackCall/issues/157), готовность маршрута [#158](https://github.com/GVMainG/PackCall/issues/158) и общую защиту бота [#159](https://github.com/GVMainG/PackCall/issues/159).
- Кандидат `c693d4f0b355c21a7ed4038cf3259b11ad6ef024`. Родитель `156698110bf3134bc530dc5753a95736dc13658c` соответствует beta.4.0.
- Диапазон dev от `1a659d1d56bfe25bc261e3cd2949615e1bf09c5b` до `dcc612a4fef049658066babf171250ac6d66df74`. Дерево кандидата совпало с верхней границей диапазона.
- В первой ревизии `cd3eaab5ab8ff432604d0e8c11a4d910fe81d8e3` стенд ждал состояния `InProgress` после `429`. Теперь подтверждённый `429` сразу освобождает закрепление. Исправление меняет сценарий стенда и эмулятор. Код приложения совпадает в обеих ревизиях.
- Проверки от 31 декабря 2026 года. Windows 11, Python 3.14.5, локальный .NET SDK 11.0.100, Docker Engine 29.8.2. Тесты Docker используют .NET 10 и PostgreSQL `18.6-alpine3.24`.

## Локальные проверки cd3eaab

| Проверка | Команда | Результат |
|---|---|---|
| Проверки из чистой копии | `python scripts/ci/checks.py --output <каталог-прогона>` | 273 файла C# в UTF-8, 231 проверка Python, 1 030 тестов .NET без пропусков. Собраны четыре образа с меткой SHA. |
| Проверка OpenSpec | `openspec validate --all --strict` | 12 из 12. |
| Приёмка панели | `python tests/acceptance/ui/run.py` | 34 сценария в браузере на том же SHA. |
| Бесплатный Telegram | `python -B tests/acceptance/telegram/mixed.py <проект>` | Два Worker. Email завершился во всех пяти сценариях. Telegram успешно отправлял, откладывал `429` и сохранял неопределённость при обрыве и тайм-ауте. |
| Платный Telegram | `python -B tests/acceptance/telegram/mixed.py <проект> --paid-budget` | Два Worker. В каждой из двух кампаний прошла одна отправка на последние 0,1 виртуальных Stars. Вторая доставка получила `Failed`. |
| Формат Bot API | `docker compose exec -T packcall.test-telegram python -B /tests/acceptance/telegram/probe.py` | В обоих профилях прошли проверки платного флага и подтверждённых `429`. |

В Windows сборка прошла с предупреждением `NU1900`. Процессу не хватало прав на системный кэш данных аудита NuGet.
Локальный прогон находится в `artifacts/ci/issue-138-cd3eaab/`. В каталоге есть `report.json`, `python.xml` и `postgres/full.trx`.
Отчёт панели находится в `tests/acceptance/ui/run-20261231-123531/results.json` копии кандидата.

Чтобы повторить проверки Telegram, поднимите тестовый Compose с двумя Worker. Используйте четыре образа, построенные `checks.py` на SHA кандидата.
Задайте `TELEGRAM_MOCK_PROFILE=free` или `paid`. Для каждого режима используйте отдельное имя проекта. [Настройка стенда](../../../tests/acceptance/telegram/README.md)

## Обновление и откат

1. На beta.4.0 выполнен `mixed.py <проект> --smoke`. Кампания завершилась с двумя доставками `Sent`. Боту задана тестовая пауза на 36 часов.
2. После остановки API и Worker получен архив `pg_dump -Fc -U packcall -d packcall -f /tmp/beta4.dump`. Проверен список архива через `pg_restore --list`.
3. Архив восстановлен на отдельном томе командой `pg_restore --single-transaction --exit-on-error -U packcall -d packcall /tmp/beta4.dump`. После сверки прежний API вернул ту же завершённую кампанию и две доставки `Sent`.
4. Кандидат `cd3eaab` обновил восстановленную БД миграцией `20261231092604_TelegramDeliveryPolicy`. ID, статус и две отправленные доставки совпали. Бюджет прежней кампании равен 0. Срок бота сохранился до `2027-01-01T21:31:34.040515Z`.

## Репетиция восстановления c693d4f

Полный `python scripts/ci/checks.py all --output artifacts/ci/issue-138-c693d4f-rerun5` из чистой копии завершился успешно. Прошли 1 030 тестов .NET и 231 проверка Python без пропусков. Собраны четыре образа с меткой SHA. Локальный отчёт находится в `artifacts/ci/issue-138-c693d4f-rerun5/`.
Приёмка панели на том же SHA прошла все 34 сценария. Отчёт находится в `tests/acceptance/ui/run-20261231-195137/results.json` копии кандидата.

Локальный Compose использовал образы приложения `cd3eaab` и обновлённый эмулятор `c693d4f`. Для адреса `900006` эмулятор подтвердил начало первого вызова. SQL показал открытую попытку с номером 1. После команды `docker compose kill -s SIGKILL packcall.worker` новый Worker завершил кампанию за 45,6 секунды. В журнале зафиксировано одно терминальное событие от нового Worker.

Команда `python -B -m unittest discover -s tests/acceptance/telegram -p 'test_*.py'` прошла пять тестов, включая конкуренцию за первый запрос сценария восстановления.

[Заметки к выпуску и порядок отката](../../releases/v0.1.0-beta.5.0.md)

## GitHub и комплект cd3eaab

- Кандидат отправлен в `test`. [Прогон GitHub Actions](https://github.com/GVMainG/PackCall/actions/runs/52999365694)
- Первые две попытки публикации остановились на чтении образа из GHCR и ошибке `unknown blob`. Третья попытка опубликовала комплект на том же SHA. GitHub подтвердил метки ревизии и digest образов.
- Digest комплекта `sha256:046b06d0be95d3d73971d504d9e277f97f5495b201d0bc645f70b8ea8fe008d8`. [Артефакт кандидата](https://github.com/GVMainG/PackCall/actions/runs/52999365694/artifacts/18344173017)
- Локальный ZIP `packcall-v0.1.0-beta.5.0.zip` подготовлен командой `python scripts/ci/release.py prepare --commit <SHA кандидата> --tag v0.1.0-beta.5.0 --bundle <артефакт кандидата> --output <каталог выпуска>`. SHA-256 `b9fcf9b27d93a52a8c5f8742bb4d8cddb9ab4f48477f6c286e5253d04d0287c9` совпал с `SHA256SUMS`.
- На выделенной ВМ прошли установка, смешанная кампания и изоляция исходящей сети. Старый сценарий восстановления остановился на ожидании закрепления. Compose-проект удалён. ВМ вернулась к `packcall-clean` и остановлена. [Отчёт стенда](https://github.com/GVMainG/PackCall/actions/runs/52999365694/attempts/3)

## GitHub и комплект c693d4f

- [Прогон GitHub Actions на test](https://github.com/GVMainG/PackCall/actions/runs/53020129977) завершился успешно. Проверки исходников, публикация комплекта и сверка digest прошли.
- Изолированный Runner `packcall-isolated-vm105-b5t` подтвердил миграцию и панель, смешанную кампанию `Sent / Sent`, запрет внешнего маршрута и восстановление Worker. Очистка Compose-проекта прошла. Регистрация Runner удалена, ВМ 105 остановлена и возвращена к `packcall-clean`.
- Digest комплекта: `sha256:1708456477ca229e3d1dc9429505ae9ae95bc2848ad9d39fa19b2143f7019f64`. Отчёт стенда и манифест сохранены в `artifacts/ci/issue-138-c693d4f-test/`.
- Предварительный допуск `python scripts/ci/release.py promote --commit c693d4f0b355c21a7ed4038cf3259b11ad6ef024 --local-report artifacts/ci/issue-138-c693d4f-rerun5/report.json` подтвердил fast-forward в `master`.

## Продвижение и публикация

- После подтверждения владельца `master` продвинут до `c693d4f0b355c21a7ed4038cf3259b11ad6ef024`. [Прогон GitHub Actions на master](https://github.com/GVMainG/PackCall/actions/runs/53026736905) завершился успешно с тем же digest комплекта и образов, что на `test`.
- Изолированный Runner `packcall-isolated-vm105-b5m` подтвердил миграцию, панель, смешанную кампанию, изоляцию сети и восстановление Worker. Нагрузочный сценарий обработал 10 000 доставок за 52,558 секунды. Очистка прошла, ВМ 105 остановлена и возвращена к `packcall-clean`.
- [Предварительный выпуск v0.1.0-beta.5.0](https://github.com/GVMainG/PackCall/releases/tag/v0.1.0-beta.5.0) опубликован 31 декабря 2026 года. Аннотированный тег `2ed45c96a9cfae2768a8cdd2065006721bde1806` указывает на SHA кандидата.
- Скачанные `packcall-v0.1.0-beta.5.0.zip` и `SHA256SUMS` проверены. SHA-256 комплекта: `a96fe3428d7de93e6d620fc3f05373f824285f2cfd891bf74e20d49d0b74b44c`.
