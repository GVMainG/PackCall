# Захват только доступных пар: comparative-замер 50 000 и EXPLAIN (задача 9, эпик 84)

- **Дата:** 2026-12-20
- **Статус:** выполнено. Сравнение 50 000 доставок с двумя Worker до/после и план запроса захвата;
  не 1M-сертификация (MEAS-5/#27 отложена владельцем 20.12.2026).
- **План:** `_bmad-output/initiative-packcall/tickets/epic-channel-operator-architecture/tickets/story-capture-available-pairs-plan.md`
- **Трассировка:** E08-REQ-20, E08-REQ-23, E08-REQ-24, INV-1, INV-2, INV-4.

## 1. Commit SHA

| Роль | SHA |
| --- | --- |
| Baseline (до изменений, baseline_revision плана) | `6e94a896001fc85a9ec79adcda33fa4d574bd971` |
| После изменений (код продукта и тесты задачи 9) | `29ef2fc2af23fc8e9bb2a3c97f556ba87091a49c` |

Оба замера выполнены на чистом дереве (`manifest.dirty=false`): baseline — из worktree
`.worktrees/baseline-6e94a89` (detached `6e94a89`, удалён после переноса артефактов),
«после» — из корня репозитория на `29ef2fc`.
Драйверы идентичны: `git diff 6e94a89..29ef2fc -- scripts/performance` пуст.
`source_sha256` продукта: baseline `3148e448de062a47cd9da6ee6d558fd30ab23323f7d422092127fe1c7bad8aba`,
после `9f578956850145da70c83a0c7f3d0806c8647f0aea6b1313ad8c54916e8fd36c`.

## 2. Стенд

| Параметр | Значение |
| --- | --- |
| Docker Server / Compose | 29.8.2 / v5.6.0 |
| Python | 3.11.15 |
| .NET SDK хоста / сборочный образ | 11.0.100 / `mcr.microsoft.com/dotnet/sdk:10.0` |
| PostgreSQL образ | `postgres:18.6-alpine3.24` `sha256:9ba53c7d41ea093baf5c1ba635ba5434c4f979880527d49bb7d9237d3193085b` (идентичен в обоих замерах и в EXPLAIN-сессии) |
| Фоновая нагрузка | контейнеры пользователя searxng, omniroute, dockhand; прогоны последовательные |

`effective_settings` идентичны (`settings_sha256 ca4475e3baef18fb68473c67e011ee5a3194a5d0e14834008b7aad94ae7c6f6c`):
Parallelism=4, BatchSize=10, lease 90 s, recovery 15 s, idle 0,25 s, error delay 5 s, HTTP timeout 5 s,
`simulate_errors=false`, `operator_mode=http`, `environment=test`, 2 Worker. Образы api/worker/http
пересобираются драйвером для каждого сеанса (ID различаются, исходники профиля http не менялись).
Подготовка (seed 50 000 контактов + формирование кампании через API) — вне окна.

## 3. Замер 50 000 доставок до/после

**Команда (одинакова, драйвер своего checkout):**

```powershell
python scripts/performance/run.py --profile small-http --count 50000 --workers 2
```

**Окно и формулы** (как в [extension-and-throughput.md](extension-and-throughput.md) §5):
окно драйвера — lifecycle `processing`→`draining`; окно БД — `campaigns.started_at` →
`max(occurred_at)` журнала Sent; throughput = 50 000 / окно. Кросс-чек по томам сеансов
(`docker run -v <project>_data:/var/lib/postgresql postgres:18.6-alpine3.24` + psql).

| Прогон | Сеанс | Окно драйвера, с | Окно БД, с | Throughput драйвер, дост./с | Throughput БД, дост./с | Уникальных Sent (БД) | Failed | Вклад Worker |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Baseline `6e94a89` | `bd79f451-f7e2-4ba9-aa66-56040293efb8` | 61,766 | 60,744 | 809,51 | 823,12 | 50 000 | 0 | 25 020 + 24 980 |
| После `29ef2fc` | `ecf81b28-2bd4-4971-8004-b9c218f54ab5` | 50,594 | 48,860 | 988,26 | 1023,33 | 50 000 | 0 | 25 020 + 24 980 |

- **Сверка отчёт==БД:** `final.json sent=50000, failed=0`, `campaign_status=2`;
  `count(DISTINCT delivery_id)` журнала `new_status=2` = 50 000 в обоих прогонах;
  `analyze.py`: `observed_terminal=50000`, `db_terminal_delta=50000`, `reconciliation_difference=0`.
- **Сравнение:** «после» быстрее baseline на **~22,1% (драйвер) / ~24,3% (БД)**;
  отношение окон baseline/после ≈ 1,221 / 1,243. Регрессии скорости нет.
- **Ограничения:** одиночные прогоны без серии (разброс не оценивался); квантование опроса
  раз в 1 с + snapshot ≤~1–2 с на окно ~50–60 с одинаково для обоих прогонов. HTTP-профиль:
  канальный ключ email зарегистрирован (`TEST_SENDER_MODE=http`), поэтому NULL-фильтр
  до/после одинаков — измеряется парный фильтр (все 50 000 доставок закреплены на
  `EmailMockAgnosticHttp` стартом кампании).
- Артефакты сеансов: baseline — `artifacts/performance/bd79f451-f7e2-4ba9-aa66-56040293efb8/`
  (перенесены из worktree до его удаления), после —
  `artifacts/performance/ecf81b28-2bd4-4971-8004-b9c218f54ab5/`
  (manifest, profile, lifecycle, processing-epoch, initial/final, final-journal,
  repeat-captures, samples, processes, inventory, clock). Docker-ресурсы удалены `cleanup.py`.

## 4. EXPLAIN (ANALYZE, BUFFERS) захвата

Сеанс подготовки: `python scripts/performance/run.py --profile small-http --count 50000 --workers 2 --prepare-only`
— `bddbe53c-5b4d-454f-b660-1aa1f1949ef1` (commit `29ef2fc`, dirty=false). Seeded-БД: 50 000
Waiting-доставок одного канала email. prepare-only не стартует кампанию, поэтому внутри
транзакции воспроизведены закрепление пары и статус старта
(`UPDATE campaigns SET status=1; UPDATE campaign_channels/deliveries SET operator='EmailMockAgnosticHttp'`).
Все EXPLAIN — в одной транзакции с `ROLLBACK` (реального захвата нет). Параметры инлайнованы
литералами (`'{email}'::text[]`, пара `email/EmailMockAgnosticHttp`); LIMIT 10, FOR UPDATE SKIP LOCKED,
clock_timestamp после блокировки — как в `DeliveryRepository.CaptureBatchAsync`.

SQL: `artifacts/performance/explain-9/capture-explain.sql`; полный вывод:
`artifacts/performance/explain-9/explain-output.txt` (psql, PGCLIENTENCODING=UTF8).

| Сценарий | Вариант | Доступ | Оценка стоимости | Факт. время, мс |
| --- | --- | --- | --- | --- |
| 1: закреплённые пары | OLD (склеивание) | Index Scan `ix_deliveries_status_id` | 0.42..9645.80 | 2.796 |
| 1: закреплённые пары | NEW (unnest) | Index Scan `ix_deliveries_status_id` + hashed SubPlan | 0.42..11082.78 | 1.228 |
| 2: 1000 legacy NULL | OLD | Index Scan `ix_deliveries_status_id` | 0.42..9727.83 | 1.259 |
| 2: 1000 legacy NULL | NEW | Index Scan `ix_deliveries_status_id` | 0.42..11173.97 | 1.197 |
| 3: `enable_bitmapscan=off` | OLD | Index Scan `ix_deliveries_status_id` | 0.42..14193.54 | 1.537 |
| 3: `enable_bitmapscan=off` | NEW | Index Scan `ix_deliveries_status_id` + hashed SubPlan | 0.42..16412.84 | 1.078 |

- **Тот же index scan `ix_deliveries_status_id`** в обоих вариантах; различие — residual-фильтр:
  OLD `((channel || '/' || operator) = ANY ('{email/EmailMockAgnosticHttp}'))`,
  NEW `ANY (channel = (hashed SubPlan 2).col1 AND operator = (hashed SubPlan 2).col2)`
  (SubPlan 2 — Function Scan `unnest` двух массивов, 1 строка). Коллизия (a/b,c)≡(a,b/c)
  устранена сравнением отдельных полей.
- Оценка планировщика для NEW выше (hashed SubPlan оценивается дороже склеивания),
  фактическое время LIMIT 10 сопоставимо/ниже; на полном потоке 50k окно «после» быстрее (§3).
  Время EXPLAIN LIMIT 10 — не измерение throughput полного пакета.
- NULL-ветка: OLD `channel = ANY(channels)` против NEW `channel = ANY(legacyChannels)`;
  при зарегистрированном канальном ключе массивы совпадают (план identical), при отсутствии
  ключа NEW не захватывает NULL (поведение защищено тестом, §5).

## 5. Тесты

| Команда | Результат | Артефакты |
| --- | --- | --- |
| `python scripts/performance/postgres_tests.py` | exit 0; **511/511 Passed, 0 skipped** | `artifacts/performance/4bb32e42-647e-4875-ba86-da96ff0a29e8/full.trx` |
| `dotnet test tests/PackCall.Test --filter "Module=Workers\|Module=Operators\|Module=Deliveries"` (Docker SDK 10.0, хостовый vstest недоступен; драйвер `artifacts/performance/filter_tests_9.py`) | exit 0; **337/337 Passed, 0 skipped** | вывод драйвера |
| `python scripts/ci/check_utf8_sources.py` | OK: 181 файл strict UTF-8, без U+FFFD | — |
| `python tests/acceptance/operators/run.py` | status=passed | `_bmad-output/implementation-artifacts/story-11-1-test-email-operator/run-20261220-225057/results.json` |

Новые факты в полном наборе (все Passed):

- `WorkerRoutePostgresTests.LegacyNullWithoutChannelKeyStaysWaitingWhilePinnedPairIsSent` —
  E08-REQ-20: модуль включён `Operators:EmailMockAgnostic:Enabled` без TEST_SENDER_MODE;
  NULL остаётся Waiting без владельца, закреплённая пара отправлена.
- `WorkerRoutePostgresTests.SlashNamesDoNotCollideAndCrossPairsAreNotCaptured` —
  E08-REQ-20: воркер только (a/b,c) затем (a,b/c) при включённых (a,x),(b,y); захвачены
  только свои пары, перекрёстные (a,y),(b,x) остаются Waiting. На baseline-фильтре
  склеивание дало бы обоим парам ключ `a/b/c` (перекрёстный захват).
- `WorkerRoutePostgresTests.RecoveryWithDifferentSendersKeepsPinnedHttpRoute` —
  E08-REQ-23: email→senderA, пара HTTP→senderB, перезапуск провайдера; вызван только
  senderB, адрес и ключ пары сохранены.
- `OperatorRegistrationTests.PinnedPairWithDifferentChannelSenderUsesPairSender` —
  INV-2/F10: разные объекты под канальным и парным ключами, закреплённая пара
  обрабатывается парным отправителем (фейки, без Postgres).
- `WorkerRoutePostgresTests.LateResultAfterRecaptureOnPinnedRouteIsNotApplied`
  (существующий, E08-REQ-24/INV-4) и `RecoveryPreservesPinnedOperatorAndRoute` — без изменений, Passed.
- `DeliveryOperatorRouteTests.CaptureFiltersPinnedPairsAndLegacyNullByChannel` — обновлён:
  legacy NULL не захватывается без зарегистрированного канального ключа и захватывается с ним.
- `WorkerRoutePostgresTests.LegacyNullRouteIsCapturedByBothWorkersWithoutOverlap` —
  сохранён: `BuildRouteProvider` регистрирует канальные ключи (смена поведения 1А).

## 6. Инструкция повторения

```powershell
# 1. После: из корня репозитория на чистом дереве целевого коммита
python scripts/performance/run.py --profile small-http --count 50000 --workers 2
# 2. Baseline: чистый worktree 6e94a89, его собственный драйвер
git worktree add --detach .worktrees/baseline-6e94a89 6e94a896001fc85a9ec79adcda33fa4d574bd971
Push-Location .worktrees/baseline-6e94a89
python scripts/performance/run.py --profile small-http --count 50000 --workers 2
Pop-Location
# 3. Сверка по БД на томах сеансов (том ещё существует)
docker run -d --name verify -v <project>_data:/var/lib/postgresql postgres:18.6-alpine3.24
docker exec -i verify psql -U postgres -d performance -qAt -c "SELECT json_build_object('unique_sent',(SELECT count(DISTINCT delivery_id) FROM delivery_status_journal WHERE new_status=2),'last_sent_utc',(SELECT max(occurred_at) FROM delivery_status_journal WHERE new_status=2),'started_at',(SELECT started_at FROM campaigns));"
docker rm -f verify
# 4. EXPLAIN: prepare-only сеанс, затем SQL из artifacts/performance/explain-9/capture-explain.sql
python scripts/performance/run.py --profile small-http --count 50000 --workers 2 --prepare-only
docker start <db-container>; docker cp artifacts/performance/explain-9/capture-explain.sql <db>:/tmp/explain.sql
docker exec -e PGCLIENTENCODING=UTF8 <db> psql -U postgres -d performance -qAt -v ON_ERROR_STOP=1 -f /tmp/explain.sql
# 5. Офлайн-анализ и очистка Docker-ресурсов (артефакты сохраняются)
python scripts/performance/analyze.py --session <session>
python scripts/performance/cleanup.py --session <session>
```

## 7. Риски и ограничения

- Одиночные прогоны до/после без серии: разброс не оценивался; квантование окна ±1–2 с.
  Направление разницы (~22–24%) существенно больше погрешности, но точная величина не сертифицирована.
- EXPLAIN с LIMIT 10 на seeded-БД показывает план и residual-фильтр, не throughput полного
  пакета; оценка стоимости NEW выше при сопоставимом фактическом времени.
- Поведение 1А меняет захват legacy NULL: без зарегистрированного канального ключа строка
  остаётся Waiting (без автоподмены, INV-2). Это осознанное изменение по решению 1А плана;
  оператор без канального ключа должен обслуживать закреплённые пары.
- Сырые артефакты хранятся локально вне Git (`artifacts/`, политика EVIDENCE.md);
  доказательность обеспечивают сводки, команды и SHA в этом отчёте.
