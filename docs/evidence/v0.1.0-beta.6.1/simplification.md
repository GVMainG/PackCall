# Сравнение упрощений v0.1.0-beta.6.1

Изменения проверяются отдельно от исправлений поведения. Сохранение гарантий важнее числа удалённых строк.

## #190 Фильтр подписки и отмена Forming

- База: `99df2d08cda9affbc166dd8be1be7e38333f9e71`.
- `ContactRepository.cs`: 202 → 196 строк, сокращение 6 строк. Одна проверка `Any` сравнивает наличие подходящей сессии с `subscribed.Value` внутри условия адреса Telegram.
- `CampaignRepository.cs`: 448 → 445 строк, сокращение 3 строк. `DeleteIfFormingAsync` возвращает задачу существующего `TryCancelFormingAsync` и не использует её логический результат.
- Сохранены фильтры `true`, `false` и без фильтра, контакт только с email, другой бот, смена адреса, отписка, конкуренция отмены и токен вызывающего кода.
- До: `artifacts/ci/issue-190-before-99df2d0/before.trx` — 27 passed, 0 failed, 0 skipped.
- После: `artifacts/ci/issue-190-after/after.trx` — 27 passed, 0 failed, 0 skipped.
- Команда: `dotnet test tests/PackCall.Test --filter "FullyQualifiedName~ContactsSearchApiPostgresTests|FullyQualifiedName~CampaignCancelApiPostgresTests|FullyQualifiedName~CampaignCancelTests|FullyQualifiedName~CampaignFormationPostgresTests|FullyQualifiedName~CampaignLifecyclePostgresTests"` на стенде SDK 10 и PostgreSQL 18.6.