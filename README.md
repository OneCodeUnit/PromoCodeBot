# PromoCodeBot

## Источник промокодов Zenless Zone Zero

Контрольный HTML из приложенного снимка Game8 содержит таблицы и пояснения в теле страницы. Для их разбора достаточно HTML-парсера без запуска JavaScript.

- [Действующие и стрим-коды](tests/Fixtures/Game8/zzz-codes.html) содержат семь строк действующих кодов, примечание об альтернативных кодах и строку `SUNCHASER` со сроком 22 ноября 2026 года, 23:59 UTC+8 (15:59 UTC). Заголовок инструкции по активации отмечает конец блока.
- [Общий архив](tests/Fixtures/Game8/zzz-expired-archive.html) содержит `HOLLOWRUN33`. Его можно добавить после инструкции по активации в тесте на исключение архивных кодов. Явно пустой блок в снимке отсутствует.

7 декабря 2026 года GET к Game8 с Windows-хоста вернул HTTP `202`, `Content-Type: text/html; charset=UTF-8` и тело размером 0 байт. Для разработки используем приложенный HTML как образец доступной страницы. Доступ из целевого контейнера проверяется при развёртывании. При таком ответе бот должен запланировать повтор и сохранить последний успешный снимок. [Статья Game8](https://game8.co/games/Zenless-Zone-Zero/archives/435683)

## Разработка

Решение использует .NET 11. Worker Service и библиотечный код находятся в `src/PromoCodeBot`, тесты в `tests/PromoCodeBot.Tests`. Получение HTML и чистый парсер Game8 относятся к модулю `Game8`. Сравнение снимков, команды Telegram и обработчик рассылки оформляются отдельно внутри того же Worker Service. Для контейнеризации предусмотрены образы `mcr.microsoft.com/dotnet/sdk:11.0` и `mcr.microsoft.com/dotnet/runtime:11.0`.

```sh
dotnet restore --locked-mode
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
```

GitHub Actions еженедельно пересчитывает lock-файлы в пределах диапазонов из `Directory.Packages.props`, выполняет Release-сборку и тесты и открывает PR при изменениях. Для создания PR с помощью `GITHUB_TOKEN` в настройках репозитория разрешите GitHub Actions создавать pull request.

