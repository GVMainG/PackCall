# Лимит сообщения при редактировании черновика — 8.11, эпик 84

Дата прогона: 2026-12-21. [Задача #95](https://github.com/GVMainG/PackCall/issues/95): проверка текста по лимитам сохранённых каналов (E08-REQ-04) без изменения снимка выборки и адресов (INV-1).

## Входы и окружение

Оба прогона используют baseline `0fdf8d6e24d7f9c0e2ddba4af6e2e1559d7851d0`. В варианте «до» к архиву baseline добавлен только финальный `CampaignEditApiPostgresTests.cs`; в варианте «после» использованы исправленные исходники и оба набора тестов. SHA-256 патчей относительно baseline (`git diff --binary --full-index`):

| Вариант | Пути в diff | SHA-256 |
| --- | --- | --- |
| До | `tests/PackCall.Test/Integration/Campaigns/CampaignEditApiPostgresTests.cs` | `65972646123536eae5b1477e7414bea434ab43c443afbb3e11f374970bcf2a4a` |
| После | `config src tests` | `f8b34956ea3b0a28631c7e82b5cc3ac8dcdbf7f239b05f8cfa368832e2b5f937` |

- Docker Server `29.8.2`, Python `3.11.15`.
- `mcr.microsoft.com/dotnet/sdk:10.0`, SDK `10.0.404`, образ `sha256:fe0fd4e93bd2fbb47c883b7a6369e5c8d3db8bf01cdc5981f6ee35fbdf3ff4fb`.
- `postgres:18.6-alpine3.24`, образ `sha256:9ba53c7d41ea093baf5c1ba635ba5434c4f979880527d49bb7d9237d3193085b`.

## Воспроизведение

Из корня репозитория на коммите исправления 8.11 (чистое дерево). Штатный runner поднимает отдельный PostgreSQL, применяет миграции и запускает .NET-тесты в Docker. Локальный драйвер и готовые TRX не требуются.

```powershell
$base = '0fdf8d6e24d7f9c0e2ddba4af6e2e1559d7851d0'
$test = 'tests/PackCall.Test/Integration/Campaigns/CampaignEditApiPostgresTests.cs'
$proof = (New-Item -ItemType Directory ('artifacts/edit-limit/replay-' + [guid]::NewGuid().ToString('N'))).FullName
$archive = Join-Path $proof 'baseline.zip'
$snapshot = Join-Path $proof 'baseline'
git diff --binary --full-index --output="$proof/baseline-test.patch" $base HEAD -- $test
git diff --binary --full-index --output="$proof/fixed-source.patch" $base HEAD -- config src tests
Get-FileHash -Algorithm SHA256 "$proof/baseline-test.patch", "$proof/fixed-source.patch"
git archive --format=zip --output=$archive $base -- config src tests scripts
Expand-Archive -LiteralPath $archive -DestinationPath $snapshot
Copy-Item -LiteralPath $test -Destination (Join-Path $snapshot $test)
Push-Location $snapshot
python scripts/performance/postgres_tests.py    # ожидается ненулевой код: два PATCH-теста
Pop-Location
python scripts/performance/postgres_tests.py    # ожидается код 0
python scripts/ci/check_utf8_sources.py
```

## Покрытие

- `PatchTelegramTextChecksLimitAndRejectedPatchKeepsDraftAndSnapshot` — Telegram: 4096 кодовых точек, включая эмодзи, → `200`; 4097 → `400 application/problem+json` с `errors.messageText`. Имя, текст, статус `Draft`, каналы, контакты и адреса доставок не меняются при отказе.
- `PatchChecksThirdChannelLimitAloneAndMixedWithEmail` — пробный канал: лимит 4 при создании и редактировании, в одиночку и вместе с Email. Email отдельно принимает 4097.
- `PatchNameOnlyKeepsLegacyTelegramTextOverLimit` — старый черновик с 4097 кодовыми точками можно переименовать; прежний текст сохраняется.
- `PatchPausedCampaignReturnsConflictEvenWhenTextExceedsLimit` — попытка изменить кампанию в `Paused` возвращает прежний `409`, данные не меняются.
- `CreateStillRejectsTelegramTextOverLimit` — существующая проверка POST для Telegram не изменилась.
- `UpdateCampaign_TextOverTelegramLimit_RejectsBeforeSave` и `UpdateCampaign_TextAtTelegramLimitAndNameOnly_KeepsText` — сервис отклоняет превышение до записи, принимает границу и не меняет текст при переименовании.

## Результаты

| Прогон | Прошло / ошибок / пропущено | Наблюдение |
| --- | --- | --- |
| До, `b7a68c3f-341b-40fc-b93e-05271bbe6ec9` | 516 / 2 / 0 | Только два сценария превышения лимита при PATCH получили `200 OK` вместо `400 Bad Request`. |
| После, `5091499d-d0b2-4ed2-a84d-773ee0b58ae6` | 520 / 0 / 0 | Оба сценария прошли. Пройдены все пять новых HTTP-тестов и оба юнит-теста; `check_trx.py --forbid-skipped` — OK. |

Сырые `full.trx` хранятся вне Git, в каталогах `artifacts/performance/<сеанс>` соответствующего дерева. Сравнение с живой схемой OpenAPI показало изменение только ответа `400` метода PATCH кампании.
