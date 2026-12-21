# Evidence эпика 84 — каналы и операторы

Тематический каталог доказательств эпика 84 (инициатива PackCall, `_bmad-output/initiative-packcall/`).
Принадлежность к вехам: эпик выполняется после 0.5; полная 1M-сертификация MEAS-5/#27
отложена владельцем 20.12.2026.

- [extension-and-throughput.md](extension-and-throughput.md) — story 8.6: проба расширения
  пробным каналом, SM-2/SM-6, comparative-замер 50 000 доставок (HEAD против baseline
  `fa4ff8e`), отчёт стоимости рефакторинга и подключения канала, инструкции.
- [capture-available-pairs.md](capture-available-pairs.md) — задача 9 (8.7): захват только
  доступных пар, comparative-замер 50 000 с двумя Worker (`29ef2fc` против baseline
  `6e94a89`), EXPLAIN захвата до/после, новые факты E08-REQ-20/23/24 и INV-2.
- [draft-message-limit.md](draft-message-limit.md) — задача 11 (8.11): лимит сообщения при
  PATCH черновика, регрессия до/после на baseline `0fdf8d6` (E08-REQ-04, INV-1), полный
  набор 520/520.
- [channel-routing-simplification.md](channel-routing-simplification.md) — задача 8.13, чистые строки и два замера 50 000 HTTP-доставок.

Сырые артефакты прогонов хранятся вне Git в `artifacts/` (политика — [EVIDENCE.md](../../EVIDENCE.md)):
сеансы замеров `artifacts/performance/epic84-50k/`, проба `artifacts/probe-channel/`,
приёмка `artifacts/acceptance/`. В отчёте указаны пути, команды воспроизведения и SHA.
