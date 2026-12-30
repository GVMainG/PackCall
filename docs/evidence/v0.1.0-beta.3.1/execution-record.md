# Проверки задач v0.1.0-beta.3.1

Эпик [#178](https://github.com/GVMainG/PackCall/issues/178), исправляющий выпуск плана
[#134](https://github.com/GVMainG/PackCall/issues/134) после #136 и до #137.
Основание — аудит #127, #135 и #136 на `fd1359b8938350743d45c2974fa45418812f7b0a`.
Коммиты исправлений набраны в `dev`; кандидат и его SHA фиксируются в задаче 3.1.10.

## 3.1.1 (#150) Подтверждение при кратком обрыве PostgreSQL

- Коммиты `0142472`, `f1ba070`. Окно одной записи 5 секунд больше не прерывает штатный
  повтор сохранения подтверждения со сроком 30 секунд: повтор ограничен собственным
  сроком и токеном остановки, каждый вызов в повторе ограничен окном 5 секунд,
  журнал, поздний успех и сверка кампании после повтора получают новое окно 5 секунд.
- До: `artifacts/issue178/before-docker/before.trx` — 3 новых теста падают на 5-й секунде
  (отмена вместо сохранения `Sent`).
- После: `artifacts/issue178/after-full2/full.trx` — 985 passed; после перестройки повтора:
  `artifacts/issue178/after-312b/full.trx` — 992 passed, 0 skipped.
- Тесты: `DbResiliencePostgresTests.SixSecondOutage_WorkerRunning_PersistsConfirmationWithSingleSend`,
  `SixSecondOutage_LeaseExpired_LateSuccessAppliesWithoutSecondSend`,
  `LostAcknowledgement_OutageDelaysReread_DoesNotDoubleWrite`.
- Воспроизведение: `py -3.14 scripts/performance/postgres_tests.py --output artifacts/issue178/after-full2`
  (нужны Docker и Python 3.11+ с зависимостями из `scripts/performance/requirements.txt`).

## 3.1.2 (#150, #151) Остановка и потеря связи до допуска

- Коммит `4e016fd`. Worker повторно проверяет остановку и шлюз доступности БД после
  проверки срока закрепления и перед каждой доставкой остатка пакета. Переподключение
  сверяет схему и маркер окружения перед возобновлением захватов.
- До: `artifacts/issue178/before-312/before.trx` — 5 падений (регистрация и HTTP после
  остановки или потери связи), 2 прошли (остаток пакета при остановке и переподключение
  уже работали).
- После: `artifacts/issue178/after-312b/full.trx` — 992 passed, 0 skipped.
- Тесты: `WorkerAdmissionTests` (4), `WorkerPostgresTests.StopDuringLeaseCheck_NoRegistrationNoHttp`,
  `GateClosedDuringLeaseCheck_NoRegistrationNoHttp`, `Reconnect_ProbeVerifiesSchemaAndMarkerBeforeCaptureResumes`.
- Воспроизведение: тот же `postgres_tests.py`.

## 3.1.3 (#149) Пропуски внутри журнала

- Коммит `bef9c0f`. Пропуск — расхождение числа уникальных номеров или максимума с
  `transition_count`; `DeliveryJournalGap` получил `MissingTransitions`; строки без номера
  не учитываются; SM-6 `journal_gaps` и сценарий F; тесты первого, промежуточного и
  последнего пропусков, старых строк без номера, замера при отказе журнала.
- До: `artifacts/issue178/before-313/before.trx` —
  `FirstMiddleAndLastGaps_DetectedWhileSentPreserved` падает (промежуточный пропуск не виден).
- После: `artifacts/issue178/after-313-314/full.trx` — 996 passed, 0 skipped.

## 3.1.4 (#146) Idempotency-Key

- Коммит `1295a73`. JSON-отпечаток экранирует переводы строк; второй запрос с тем же
  ключом и другим текстом или именем получает 409. Сохранённые ключи прежней формулы
  воспроизводятся сравнением с legacy-отпечатком.
- До: `artifacts/issue178/before-314/before.trx` — 2 падения (201 вместо 409).
- После: `artifacts/issue178/after-313-314/full.trx` — 996 passed.
- Тесты: `CampaignIdempotencyTests.NewlineShiftBetweenNameAndTextConflicts`,
  `CampaignIdempotencyApiPostgresTests.NewlineShiftGets409AndLegacyFingerprintStillReplays`.

## 3.1.5 (#144) Панель: пустой элемент канала

- Коммит `e01b93f`. `importAddressText` не падает на `null` внутри `channels`; добавлен
  браузерный сценарий S31 (`{"channels":[null]}` в первой записи, сохранённая и ошибочная
  записи рядом).
- До: `tests/acceptance/ui/run-20261230-114100/results.json` — FAIL S31.
- После: `tests/acceptance/ui/run-20261230-114324/results.json` — passed, 33 проверки,
  включая S31.
- Воспроизведение: `& "$HOME\.venvs\packcall-ui\Scripts\python.exe" tests/acceptance/ui/run.py`.

## 3.1.6 (#133) Неполные и противоречивые отчёты

- Коммит `ed3850c`. `check_junit` отклоняет failure/error в testcase и сводке;
  `check_trx` отклоняет результаты не Passed/NotExecuted и failure-счётчики;
  `release.local_evidence` требует обязательные шаги отчёта, включая `dotnet build`.
- До: `artifacts/issue178/before-316-pytest.txt` — 6 новых тестов падают (все три
  сценария аудита воспроизведены); после — 24 теста классов и 130 тестов быстрого
  набора Python проходят.

## 3.1.7 (#148) Диапазон второго повтора

- Коммит `f97f61a`. Случайная добавка считается долей базовой задержки
  (`JitterFactor` = 0.2): 30–36 и 120–144 секунды; SQL берёт границы из
  `BaseDelay`/`MaxDelay`; настройки `appsettings.json` и SM-6 compose обновлены.
- До: временный скрипт показал `first: 30-36`, `second: 120-126`.
- После: `first: 30-36`, `second: 120-144`.
- Тесты: `DeliveryRetryOptionsTests` — обе границы без случайной выборки, масштабирование
  добавки, отказ недопустимых настроек.

## Задача 3.1.8 (#178): регрессия, SM-6 и панель

- Полный набор .NET после всех правок: `artifacts/issue178/after-317/full.trx` —
  1000 passed, 0 skipped, exit 0.
- Быстрый набор Python: 130 passed, 101 subtests passed; проверка UTF-8: 255 файлов.
- SM-6 A на `49f8e908121f0fbc77cc7d359f50ad7fb1d4d846`: passed, 8 сценариев,
  `false_sent=0`, `false_failed=0`, `artifacts/acceptance/sm6-a/fc35236f03c6`.
- SM-6 B–F на том же SHA: passed, `artifacts/acceptance/sm6-bc/527dc4f0bf8b`.
- Панель: см. 3.1.5.
- Воспроизведение SM-6: `py -3.14 tests/acceptance/workers/sm6/run.py` и
  `py -3.14 tests/acceptance/workers/sm6/run_bc.py` из чистого checkout.

## Задача 3.1.9 (#178): обновление с beta.3.0, сохранность данных и откат

- Локальная репетиция 2026-12-30 на Windows с Docker 29.8.2, Python 3.14 и образом
  PostgreSQL 18.6. Образы beta.3.0 (`fd1359b`) и текущего `dev` собраны из своих
  worktree под разными именами реестров; проект `packcall-reh-b31`, порты 18082/18083,
  операторы выключены, окружение prod.
- Установка beta.3.0: контакт `Rehearsal B31` и черновик кампании созданы через API,
  маркер `prod`, 11 миграций (последняя `20261229140014_RestorationState`). Дамп
  `pg_dump -Fc` (23 298 байт) снят и проверен `pg_restore --list`.
- Обновление: остановлены api/worker/ui, запущены образы и панель beta.3.1 с тем же
  проектом и томом. API Ready, контакт и черновик на месте, счётчики схемы те же
  (11 миграций, маркер `prod`), панель отвечает 200, Worker работает.
- Откат: остановлены сервисы beta.3.1, запущены образы и панель beta.3.0 с тем же
  проектом и томом. API Ready, контакт и черновик сохранены, схема та же, панель 200.
- Дамп восстановлен в чистую БД `verify_restore` (`pg_restore --single-transaction
  --exit-on-error`): `contacts = 1`.
- После репетиции проект удалён вместе с томом и сетью, worktree и временные файлы
  удалены, локальные образы репетиции удалены.
- Матрица гарантий и описание CI-скриптов обновлены: `docs/guarantees.md`,
  `scripts/ci/README.md`, `docs/architecture/README.md`. Заметки выпуска:
  [docs/releases/v0.1.0-beta.3.1.md](../../releases/v0.1.0-beta.3.1.md).
