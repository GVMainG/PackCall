# Execution record — v0.1.0-beta.1.0

Коммит: `06b4a8a37b8dc1b960ad67f14a0e73fcd067ed6e`. Дата выпуска: 2026-12-29.

## Локальный полный прогон

- Команда: `python scripts/ci/checks.py all --output ~/release-report`
  (venv: pytest 9.2.0, jsonschema 4.26.0, PyYAML 6.0.5).
- Место: Test-ВМ `packcall-test` (Ubuntu, Linux 6.8.0-107-generic), чистый клон
  `git clone --depth 1 --branch test https://github.com/GVMainG/PackCall`
  (HEAD = коммит выпуска, `git status --porcelain` пуст).
- Окружение: .NET SDK 10.0.405, Docker 29.4.0, Python 3.12.3,
  PostgreSQL 18.6-alpine3.24 (контейнер), SDK-контейнер
  `mcr.microsoft.com/dotnet/sdk:10.0`.
- Результат: `passed`, 17 команд с exit 0, 254.6 s; .NET 897 passed / 0 skipped
  (`full.trx`), Python без пропусков (`python.xml`). Сводный отчёт:
  [report.json](report.json).
- Сырые TRX/JUnit: `~/release-report/postgres/full.trx` и
  `~/release-report/python.xml` на Test-ВМ; рабочая копия —
  `artifacts/release-local/` на машине владельца (вне Git).

## GitHub Actions

- test: run [52477908287](https://github.com/GVMainG/PackCall/actions/runs/52477908287),
  attempt 2 (повторный запуск владельца), все 5 заданий success: проверки
  исходников, публикация комплекта в GHCR по digest, сверка по digest,
  изолированный Runner, переносимость на чистой машине GitHub.
- master: run [52479240766](https://github.com/GVMainG/PackCall/actions/runs/52479240766),
  обязательные задания success (проверки исходников, сверка комплекта,
  изолированный Runner); публикация пропускается, комплект берётся из
  test-прогона того же SHA.
- Повторная публикация (attempt 2) переиспользовала digest без пересборки.
- Артефакты прогонов: `candidate-<SHA>`, `stand-self-hosted-<SHA>-<attempt>`,
  `isolated-runner-<SHA>-<attempt>`; команда получения:
  `gh run download <run-id> --repo GVMainG/PackCall --name <артефакт>`.
- Push тега не запускает workflow: новых прогонов после публикации нет.

## Стенды

- Runner VM `packcall-ci-lab`: rootless Docker, nftables блокирует внутренние
  сети; одноразовые Runner `packcall-isolated-vm105-t4` (test) и
  `packcall-isolated-vm105-m3` (master), регистрация удаляется после задания.
- test stand: 1000 доставок; master stand: 10000 доставок; portability: тот же
  сценарий на `ubuntu-24.04`. Отчёты стендов — артефакт
  `stand-self-hosted-<SHA>-<attempt>` (`report.json`: миграции, панель,
  смешанная кампания, изоляция эмуляторов, восстановление Worker, очистка).

## Репетиция установки (Test-ВМ, проект packcall-rehearsal)

- Комплект: `packcall-v0.1.0-beta.1.0.zip`, SHA-256
  `1243eb24cf9f149bb50d3b7b75996470ce9ab7310970c4a77fe0abc1133ecf6c`
  (`sha256sum -c SHA256SUMS` — OK).
- Анонимный pull образов GHCR по digest прошёл; запуск
  `docker compose -p packcall-rehearsal --env-file .env -f docker-compose.yml up -d --no-build`,
  порты loopback 18080/18081, операторы выключены.
- Чистая установка: migrator exit 0, `GET /api/operators` = `[]`, панель
  HTTP 200, маркер БД `prod`.
- Тестовая запись: контакт `Rehearsal Contact` (email `rehearsal@example.com`),
  id `374927e7-553c-4ea5-a996-42c7b7ae9a32`.
- Обновление тем же комплектом (`up -d --no-build`): запись сохранена.
- Откат (`down` без `-v`, затем `up` прежнего комплекта): запись сохранена.
- Дамп: `pg_dump -Fc` (20952 байт, TOC 58), `pg_restore --list` читается;
  восстановление в новый том проекта `packcall-restore`
  (`pg_restore --single-transaction --exit-on-error`): маркер `prod`, 1 контакт.
- Очистка: оба проекта `down -v`, тома и сети удалены.

## Блокировка ошибочного выпуска

- `release.py publish --commit 3e6ad3e271ff3e39e4be6a1ddd91ef408cf30511`
  (прежний кандидат) заблокирован: локальный отчёт не соответствует SHA
  (exit 1).
- Допуск: правило-тесты (`tests/tools/ci/test_runner_guard.py`,
  `test_release.py` и др.) прошли в локальном прогоне и GitHub checks;
  push в `dev` и push тега не запускают workflow; другой отправитель и чужой
  повторный запуск отсекаются условиями workflow (ID владельца,
  `triggering_actor == actor`) и подтверждением запусков из форков.

## Публикация

- Команда (подтверждение владельца получено 2026-12-29):
  `python scripts/ci/release.py publish --commit 06b4a8a37b8dc1b960ad67f14a0e73fcd067ed6e --tag v0.1.0-beta.1.0 --local-report artifacts/release-local/report.json --notes artifacts/release-notes-v0.1.0-beta.1.0.md --output artifacts/release-kit --apply`.
- Аннотированный тег `v0.1.0-beta.1.0` указывает на коммит выпуска;
  GitHub Release — prerelease, активы: `packcall-v0.1.0-beta.1.0.zip`
  (97257 байт) и `SHA256SUMS`.
- SHA тега = SHA локального отчёта = SHA манифеста = SHA заметок.
