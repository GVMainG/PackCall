# Подготовка кандидата на выпуск

Обычная разработка идёт в `dev`. Ветка `gv` хранит прежнюю историю. Ветка `test`
указывает на текущего кандидата или совпадает с `master`, если кандидата ещё нет.
Границы выпусков и версии выбирает владелец. [Эпик CI/CD #127](https://github.com/GVMainG/PackCall/issues/127)
и [миграция веток #128](https://github.com/GVMainG/PackCall/issues/128).

## Выбор изменений

1. Выполните `git fetch --no-tags origin`.
2. Запишите полные SHA текущих `origin/master` и `origin/test`.
3. Выберите пару SHA из `origin/dev`. Начало диапазона задаёт состояние до первого
   изменения. Конец диапазона включает последнее изменение кандидата.
4. Для следующего выпуска возьмите начало из строки `PackCall-Dev-To` последнего
   принятого кандидата. Для первого выпуска определите начало вручную. История
   `master` содержит сводные коммиты. Старый тег и соответствующий коммит в
   `master` могут иметь разные деревья.

## Один коммит на базе master

Скопируйте полные SHA в переменные. Запустите команды из чистой отдельной копии
репозитория в Bash, например в Git Bash на Windows. Укажите своё описание выпуска
в сообщении коммита.

```bash
set -e
base='<SHA origin/master>'
previous_test='<SHA origin/test>'
from='<SHA dev до изменений кандидата>'
to='<SHA dev с последним изменением кандидата>'

test -z "$(git status --porcelain)"
test "$base" = "$(git rev-parse origin/master)"
test "$previous_test" = "$(git rev-parse origin/test)"
git merge-base --is-ancestor "$from" "$to"
git merge-base --is-ancestor "$to" origin/dev
git switch --detach "$base"

patch=$(mktemp)
trap 'rm -f -- "$patch"' EXIT
git diff --binary --full-index --output="$patch" "$from" "$to" --
test -s "$patch"
git apply --3way --index "$patch"
git diff --cached --check
git diff --cached --stat
```

Сверьте подготовленные изменения с выбранным диапазоном. Если Git сообщает о
конфликте, разберите его в отдельной копии. Проверьте отличия от диапазона
и запишите объяснение в сообщение коммита.

```bash
git commit -m 'feat: Подготовил согласованные изменения к выпуску' \
  --trailer "PackCall-Dev-From: $from" \
  --trailer "PackCall-Dev-To: $to"
test "$(git rev-parse HEAD^)" = "$base"
git fetch --no-tags origin
test "$(git rev-parse origin/master)" = "$base"
git push --no-follow-tags \
  --force-with-lease="refs/heads/test:$previous_test" origin HEAD:refs/heads/test
```

Если кандидат не прошёл проверки, соберите замену от текущей `master`. Возьмите
начало диапазона из последнего **принятого** кандидата. Укажите в команде
полученный после fetch SHA старого `test`. Если кто-то уже обновил `test`,
Git отклонит push.

После успешных проверок владелец сверяет результаты с SHA кандидата. Продвижение
в `master` выполняется через fast-forward, когда единственный родитель
кандидата совпадает с текущей `master`. Сценарий допуска описан в
[задаче #133](https://github.com/GVMainG/PackCall/issues/133).

## Ревизия старых выпусков

Исходной базой после переноса веток служит опубликованный коммит
`07a068cf78832e8d9d539cf3bbcf5bbfa607f765`. Старые теги удалены по разовому
решению владельца. Резервная копия Git хранит исходные ветки и объекты тегов.

По разовому решению владельца [#128](https://github.com/GVMainG/PackCall/issues/128)
`master` и `test` начаты заново с первого кандидата `v0.1.0-beta.1.0`: это корневой
коммит без родителя с полным деревом выбранного диапазона `dev`. Прежняя история
`master` сохранена в резервных ветках. Следующие кандидаты готовятся на текущей
`master` обычным порядком выше.

При ревизии проверьте команды и ссылки в [правилах выпуска](README.md),
[правилах отчётности](../EVIDENCE.md) и отчётах в `docs/evidence/`. Оставьте
исходный SHA в каждом историческом результате. Если команда использует
удалённый тег, добавьте его исходный SHA как способ воспроизведения.
