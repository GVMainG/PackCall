# Проверки задач v0.1.0-beta.3.0

Эпик #136 «Попытки, журнал и восстановление», этап 3 из 9 плана #134.
Кандидат: `fd1359b8938350743d45c2974fa45418812f7b0a` (единственный коммит на базе
master `53ca93f1cc6f9bfff7e31a1ae098c0abe36edc53`; диапазон dev
`d1a8bcd07e8716c61bb6bb3d1a92dd5b389ea080..fd6d4ea90c8b23f0a96777f718d1e9d1f89ba38f`).

## Задачи 3.1–3.3 (#148): счётчики, регистрация попытки, DeliveryRetry

- Коммиты: `3fd0430` (счётчики и чтение статусов клиентами), `61bb59c` (регистрация
  попытки), `a78a18c` (DeliveryRetry).
- Миграции `20261229130121_DeliveryAttemptCounters`, `20261229130816_DeliveryAttemptRegistration`:
  `attempt_count`, `outcome_count`, `unknown_count`, `next_attempt_at`, `transition_count`
  в `deliveries`; `transition_no`, `attempt_no` в `delivery_status_journal`. Без backfill.
- Регистрация под `FOR UPDATE` до HTTP, идемпотентна в рамках закрепления; восстановление
  учитывает зарегистрированную попытку без исхода; `429` не расходует лимит; отказ после
  неопределённости продолжает повторы до лимита (решение владельца 2026-12-29).
- Проверки: `dotnet build PackCall.slnx -c Release` — 0 ошибок;
  `python scripts/performance/postgres_tests.py` — 953 Passed, 0 Skipped
  (`artifacts/ci/beta3-task33-r2`, вне Git). Ключевые тесты:
  `DeliveryAttemptCountersMigrationTests`, `DeliveryAttemptRegistrationPostgresTests`,
  `DeliveryRetryPostgresTests`, `DeliveryStatusReadPostgresTests`.
- Задача #148 закрыта с доказательством: комментарий 8187334430.

## Задача 3.4 (#149): пакетный журнал переходов

- Коммит `a02fb0d`. Нумерация переходов вместе со сменой состояния; захват и восстановление
  пишутся пакетами после сохранения результата; ошибка журнала не отменяет результат;
  пропуски выявляет `GetJournalGapsAsync`.
- Проверки: 959 Passed, 0 Skipped (`artifacts/ci/beta3-task34-r2`). Ключевые тесты:
  `DeliveryJournalPostgresTests` (пакет из 10 доставок, пропуск после отказа журнала после Sent).
- Задача #149 закрыта с доказательством: комментарий 8187631031.

## Задачи 3.5–3.6 (#150): недоступность БД и поздний успех

- Коммит `68fcb89`. Ожидание БД при запуске (`DbWaitTimeout`), шлюз доступности с проверкой
  схемы и окружения после переподключения, повтор фиксации из памяти с перечитыванием
  состояния без нового HTTP. Поздний успех по `DeliveryId`+`AttemptNo`; для Telegram
  сверяются чат и `message_id`; `Sent` не понижается, счётчики не удваиваются.
- Проверки: 981 Passed, 0 Skipped (`artifacts/ci/beta3-task37-parallel`). Ключевые тесты:
  `DbResiliencePostgresTests`, `LateSuccessPostgresTests`, `LateSuccessServiceTests`,
  `SchemaGateTimeoutTests`.
- Задача #150 закрыта с доказательством: комментарий 8188612204.

## Задача 3.7 (#151): штатная остановка и восстановление копии

- Коммиты `68fcb89`, `ea3c88d`. Общие сроки 20 и 5 секунд без продления закреплений;
  маркер `packcall_restoration_state` блокирует запуск до сверки кампаний; порядок возврата
  из копии описан в `docs/architecture/README.md`.
- Проверки: остановка двух параллельных вызовов, прерванное восстановление, обычное
  переподключение без смены статусов (`DeliveryWorkerTests`, `WorkerPostgresTests`).
- Задача #151 закрыта с доказательством: комментарий 8188614346.

## Задача 3.8 (#152): SM-6 с Toxiproxy

- Коммиты `e672ef8`, `c07a9ce`, `7e97367`. Toxiproxy во временном проекте; сценарии
  `limit`, `late-success`, `stale-result`, `journal-failure`, `toxi-timeout`, `toxi-down`.
  Дефект, найденный приёмкой: отмена закрепления прерывала фиксацию полученного ответа —
  исправлено независимым сроком записи 5 секунд.
- SM-6 A: passed, 8 сценариев, `false_sent=0`, `false_failed=0`
  (`artifacts/acceptance/sm6-a/3235bdb9c62b`, вне Git).
- SM-6 B/C/D/E: passed (`artifacts/acceptance/sm6-bc/c7a8156b15c4`, вне Git).
- .NET: 982 Passed, 0 Skipped (`artifacts/ci/beta3-task38-persist-r2`).
- Матрица гарантий обновлена: `docs/guarantees.md`.
- Задача #152 закрыта с доказательством: комментарий 8189432774.

## Задача 3.9 (#136): проверки кандидата и выпуск

- Дата: 2026-12-29. Кандидат `fd1359b8938350743d45c2974fa45418812f7b0a` (ветка `test`).
- Локальный полный прогон: Test-ВМ `packcall-test` (Ubuntu, Docker 29.4.0, .NET SDK 10.0.405,
  Python 3.12.3), чистая копия `~/packcall-release-beta3` на SHA кандидата,
  `checks.py all --output ~/release-report-beta3`: **passed**, 17 команд exit 0.
  Сводный отчёт: `artifacts/release-local-beta3/report.json` (вне Git), сырые
  `full.trx`/`python.xml` там же и на ВМ.
- GitHub Actions test: run [52546030136](https://github.com/GVMainG/PackCall/actions/runs/52546030136),
  все обязательные задания success: проверки исходников, публикация комплекта в GHCR,
  сверка по digest, изолированный Runner (rootless, ephemeral `packcall-isolated-vm105-b3t`),
  стенд test passed. Переносимость пропущена: трейлер `PackCall-Verify-Portability` не добавлен.
- Репетиция на Test-ВМ (проекты `packcall-rehearsal-b3`, `packcall-restore-b3`,
  порты 18082/18083 и 18086/18087, операторы выключены):
  комплект `packcall-v0.1.0-beta.3.0.zip` проверен `sha256sum -c SHA256SUMS`;
  чистая установка beta.2: migrator exit 0, `GET /api/operators` = `[]`, панель 200, маркер `prod`;
  контакт `Rehearsal B3` и черновик кампании созданы; дамп до обновления прочитан `pg_restore --list`;
  обновление beta.2 → beta.3 применяет три миграции и сохраняет контакт, кампанию и доставки
  (счётчики нулевые, `next_attempt_at` пуст, статистика содержит `unknown`/`cancelled`);
  прямой откат прежним комплектом на новой схеме блокируется SchemaGate;
  дамп восстановлен в чистый том отдельного проекта (`pg_restore --single-transaction --exit-on-error`),
  контакт и маркер на месте, прежний API работает; все проекты удалены с томами.
- Продвижение и публикация — с подтверждения владельца 2026-12-29:
  `release.py promote --commit fd1359b… --local-report artifacts/release-local-beta3/report.json --apply`
  (fast-forward master до кандидата); GitHub master run
  [52548823311](https://github.com/GVMainG/PackCall/actions/runs/52548823311) success
  (проверки исходников, сверка комплекта по digest, изолированный Runner
  `packcall-isolated-vm105-b3m`, стенд master); публикация образов на master пропущена,
  комплект взят из test-прогона того же SHA.
- Публикация: `release.py publish --commit fd1359b… --tag v0.1.0-beta.3.0
  --local-report artifacts/release-local-beta3/report.json --notes docs/releases/v0.1.0-beta.3.0.md
  --output artifacts/release-kit-beta3 --apply`.
- Аннотированный тег `v0.1.0-beta.3.0` указывает на `fd1359b8938350743d45c2974fa45418812f7b0a`;
  GitHub Release — prerelease, активы `packcall-v0.1.0-beta.3.0.zip` (102475 байт) и `SHA256SUMS`.
- Сверка: SHA тега = SHA master = SHA test = SHA локального отчёта = SHA манифеста.
- Runner-ВМ 105 возвращена к чистому снимку `packcall-clean` после заданий.
- Заметки: [docs/releases/v0.1.0-beta.3.0.md](../../releases/v0.1.0-beta.3.0.md).