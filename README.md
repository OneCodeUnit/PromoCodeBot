# PromoCodeBot

[![CI](https://github.com/OneCodeUnit/PromoCodeBot/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/OneCodeUnit/PromoCodeBot/actions/workflows/ci.yml?query=branch%3Amaster)
[![Тесты](https://onecodeunit.github.io/PromoCodeBot/badges/tests.svg)](https://github.com/OneCodeUnit/PromoCodeBot/actions/workflows/ci.yml?query=branch%3Amaster)
[![Покрытие строк PromoCodeBot](https://onecodeunit.github.io/PromoCodeBot/badges/coverage.svg)](https://github.com/OneCodeUnit/PromoCodeBot/actions/workflows/ci.yml?query=branch%3Amaster)
[![Trivy — HIGH и CRITICAL с доступным исправлением](https://onecodeunit.github.io/PromoCodeBot/badges/security.svg)](https://github.com/OneCodeUnit/PromoCodeBot/actions/workflows/ci.yml?query=branch%3Amaster)
[![Последняя стабильная версия](https://onecodeunit.github.io/PromoCodeBot/badges/version.svg)](https://github.com/OneCodeUnit/PromoCodeBot/tags)
[![.NET](https://onecodeunit.github.io/PromoCodeBot/badges/dotnet.svg)](Directory.Build.props)
[![Лицензия](https://onecodeunit.github.io/PromoCodeBot/badges/license.svg)](LICENSE)

Telegram-бот для промокодов **Zenless Zone Zero**, **Petit Planet**, **Genshin Impact** и **Honkai: Star Rail**. Показывает коды из Game8 и присылает новые по подписке. В чате можно скопировать код или открыть страницу активации.

**[Открыть @hoyogamescodebot в Telegram](https://t.me/hoyogamescodebot)** · [Политика конфиденциальности](PRIVACY.md)

## Как пользоваться ботом

1. Откройте личный чат с ботом и нажмите **Запустить** или отправьте `/start`.
2. Чтобы посмотреть коды, нажмите **Все коды** или **Новые** и выберите пару, например **Zenless Zone Zero × Game8**. В карточке указано время последней успешной проверки источника.
3. Чтобы получать новые коды, нажмите **Подписаться**, выберите пару и формат **Текст** или **Ссылка**, затем подтвердите подписку. Если действующие коды уже есть в каталоге, бот пришлёт их после подписки. Для каждой пары можно оформить отдельную подписку.

| Команда | Что делает |
| --- | --- |
| `/start` | Открывает главное меню. |
| `/codes` | Показывает каталог для выбранной пары. |
| `/new` | Показывает последнюю подборку новых кодов для выбранной пары. |
| `/subscribe` | Оформляет подписку. |
| `/subscriptions` | Показывает подписки и позволяет менять формат выдачи для каждой из них. |
| `/notifications` | Задаёт час доставки для всех подписок чата. Часовой пояс указан в меню. |
| `/unsubscribe` | Позволяет отменить подписку или удалить данные чата из базы бота. |

Бот проверяет Game8 раз в день для каждой игры. Страницы загружаются по очереди. После завершения каждого запроса к Game8, в том числе неудачного, бот выдерживает паузу не менее секунды перед следующим запросом.

Клиент Game8 запрашивает HTML, поддерживает gzip, Brotli и Deflate и хранит cookies в памяти до перезапуска с учётом срока их действия.

Для каждой игры бот делает до шести попыток за суточный цикл. При HTTP 202 пауза после первой, второй, третьей, четвёртой и пятой попытки составляет соответственно 1, 2, 4, 6 и 8 часов. При других сбоях бот повторяет проверку через час. Новый суточный цикл начинает отсчёт заново.

Если Game8 указывает более поздний срок в `Retry-After` (секунды или HTTP-дата), бот откладывает проверку этой страницы до указанного срока. Ограничение сохраняется в SQLite и действует даже после перезапуска и смены суточного цикла.

Если первый запрос к Game8 и два повтора не дали пригодной страницы, бот обращается к резервному сайту для этой игры. Если `Retry-After` от Game8 переносит запрос в следующий суточный цикл, бот обращается к резерву сразу после этого ответа. Учитываются тайм-ауты, сетевые ошибки, HTTP 202, другие статусы кроме 200 и ошибки разбора. Например, при трёх HTTP 202 подряд без `Retry-After` первый запрос к резерву произойдёт примерно через три часа после начала проверки.

Для [Zenless Zone Zero](https://www.prydwen.gg/zenless/codes), [Honkai: Star Rail](https://www.prydwen.gg/star-rail/codes) и [Genshin Impact](https://www.prydwen.gg/genshin-impact/codes) резервом служит Prydwen, для [Petit Planet](https://petithub.ru/promocodes/) — PetitHub.

При успехе бот добавляет новые действующие коды в существующий каталог, указывает их источник в карточках и завершает цикл. Истёкший код снова появляется, если резерв явно указывает более поздний срок действия. Подписки остаются прежними. Коды, которых нет в резервном списке, сохраняются до истечения известного срока или следующей успешной проверки Game8. Если оба сайта недоступны или резерв превышает допустимый объём каталога, бот сохраняет предыдущий каталог. На следующих попытках бот сначала проверяет Game8, а при сбое может обратиться к резерву. У каждого сайта свой срок `Retry-After`, который сохраняется в SQLite после перезапуска.

Бот сохраняет прогресс после подтверждения отправки каждой части. Если Telegram принял сообщение, но ответ потерялся или бот завершился до записи результата, при повторе возможен дубликат. В журнале неопределённый результат сетевого запроса отмечается `delivery outcome uncertain` с номером плана и части. При аварийной остановке последняя запись может отсутствовать.

В режиме **Сразу** новые коды отправляются после того, как бот их найдёт. Для доставки в удобное время выберите целый час в меню `/notifications`.

Страницы источника · [Zenless Zone Zero](https://game8.co/games/Zenless-Zone-Zero/archives/435683) · [Petit Planet](https://game8.co/games/Petit-Planet/archives/636577) · [Genshin Impact](https://game8.co/games/Genshin-Impact/archives/304759) · [Honkai: Star Rail](https://game8.co/games/Honkai-Star-Rail/archives/410296)

## Как запустить своего бота

Понадобятся Git, Docker с командой `docker compose` и возможность запускать Linux-контейнеры `amd64`. Контейнеру нужен доступ к Game8, Prydwen, PetitHub и Telegram Bot API.

1. Создайте бота командой `/newbot` у [@BotFather](https://t.me/BotFather) и сохраните выданный токен.
2. Скачайте проект и создайте `.env` из шаблона. Команды ниже подходят для Bash и PowerShell.

   ```sh
   git clone https://github.com/OneCodeUnit/PromoCodeBot.git
   cd PromoCodeBot
   cp .env.example .env
   ```

3. Укажите в `.env` токен и пути на хосте Docker. Перед первым запуском создайте каталог данных и файл ключа. Для новой базы сгенерируйте ключ командой `openssl rand -hex 32` и сохраните его одной строкой в этом файле. Пользователю контейнера нужны права записи в каталог данных и чтения файла ключа.

   ```dotenv
   PROMOCODEBOT_IMAGE=promocodebot:local
   TELEGRAM_BOT_TOKEN=<токен от BotFather>
   PROMOCODEBOT_DATA_DIR=<папка бота>/data
   PROMOCODEBOT_DATABASE_KEY_FILE=<папка бота>/secrets/database_key
   ```

4. Соберите образ и запустите контейнер из корня проекта.

   ```sh
   docker build --pull --platform linux/amd64 --tag promocodebot:local .
   docker compose up -d --pull never
   docker compose logs -f bot
   ```

5. Откройте своего бота в Telegram, отправьте `/start` и проверьте `/codes`. Первую проверку Game8 бот запускает при старте с новой базой. Для одного токена запускайте один экземпляр бота.

### Настройки и данные

| Переменная в `.env` | Значение по умолчанию | Назначение |
| --- | --- | --- |
| `PROMOCODEBOT_IMAGE` | `ghcr.io/onecodeunit/promocodebot:latest` | Образ для запуска. Для локальной сборки укажите `promocodebot:local`. |
| `PROMOCODEBOT_CHECK_TIME` | `09:00` | Середина ежедневного окна проверки Game8. Для каждой игры время выбирается в пределах часа до или после неё. |
| `PROMOCODEBOT_TIME_ZONE` | `Europe/Moscow` | Часовой пояс проверок и меню уведомлений. |
| `PROMOCODEBOT_DATA_DIR` | `<папка бота>/data` | Каталог хоста с базой данных, подключается к `/app/data`. |
| `PROMOCODEBOT_DATABASE_KEY_FILE` | `<папка бота>/secrets/database_key` | Файл ключа на хосте, доступный боту по пути `/run/secrets/database_key`. |

Внутри контейнера база SQLite хранится в `/app/data/promocodebot.db`. Храните резервную копию ключа отдельно от резервной копии базы. Перед обновлением до схемы 11 сохраните копию остановленной базы, чтобы при откате её могла открыть предыдущая версия бота.

Чтобы обновить экземпляр, обновите исходники и повторите `docker build` и `docker compose up -d --pull never` с тем же каталогом данных и файлом ключа. Для остановки используйте `docker compose down`.

Если образ опубликован в GHCR, оставьте `PROMOCODEBOT_IMAGE` закомментированной для тега `latest` или укажите полный адрес образа с нужным тегом. Для запуска и обновления выполните `docker compose pull` и `docker compose up -d`. Образы Linux `amd64` публикуются через CI при отправке релизного тега вида `v1.2.3`.

### Журнал работы

Бот пишет технические сообщения в консоль. Для просмотра выполните `docker compose logs -f bot`. Каждая запись начинается с даты и времени в формате `dd.MM HH:mm:ss`, например `19.12 13:14:59`. Метка всегда соответствует UTC+3 независимо от `PROMOCODEBOT_TIME_ZONE` и часового пояса контейнера.

В журнал попадают проверки Game8, результаты обновления базы, статусы рассылки и ошибки Telegram API. Бот не журналирует команды пользователей, нажатия кнопок, отправку и обновление карточек по запросу.

При HTTP-статусе Game8, отличном от 200, бот записывает статус, `x-amzn-waf-action`, имя сервера, тип и размер содержимого, если они доступны, и `Retry-After`. Значение `x-amzn-waf-action=challenge` означает, что AWS WAF запросил проверку клиента. Сам по себе HTTP 202 не подтверждает её. Бот сохраняет предыдущий каталог и не выполняет JavaScript.

В `compose.yaml` для Docker настроена ротация журнала до трёх файлов по 10 МиБ на контейнер. Сам бот файлы журналов больше не создаёт. После обновления старые файлы в `/app/data/logs/` остаются на диске и больше не удаляются автоматически.

### Запуск через VPN в сети Caddy

Если HTTP CONNECT-прокси с выходом через VPN доступен в общей Docker-сети Caddy, укажите его адрес в `.env`. В примере `vpn-proxy:3128` — имя и порт прокси в этой сети. Укажите фактические значения вашего сервера.

```dotenv
CADDY_NETWORK=proxy
HTTPS_PROXY=http://vpn-proxy:3128
NO_PROXY=localhost,127.0.0.1
```

Проверьте, что сеть уже существует, и запустите бота:

```sh
docker network inspect proxy
docker compose up -d
docker compose logs --tail=100 bot
```

Если сеть называется иначе, используйте её имя и в `.env`, и в `docker network inspect`. Для локального образа добавьте `--pull never` к `up`. После запуска проверьте `/start` в Telegram и результат проверки Game8 в журнале. `HTTPS_PROXY` направляет запросы обоих клиентов через VPN-прокси. Сеть Caddy обеспечивает доступ к его адресу.

## Разработка

Для сборки и тестов установите SDK .NET 11. Проект использует `net11.0`, а `dotnet` выбирает установленный SDK без `global.json`. Команды работают в Windows и Linux. Тесты используют xUnit v3 версии 4 и адаптер VSTest для `dotnet test`.

```sh
dotnet build -c Release
dotnet test -c Release --no-build
dotnet package list --include-transitive --no-restore
```

В VS Code доступны профили **PromoCodeBot: без Telegram** и **PromoCodeBot: с Telegram (.env)**. Оба используют базу `.local/data/promocodebot.db`. Перед первым запуском создайте каталог `.local/secrets` и запишите отдельный случайный ключ в файл `.local/secrets/database-key`. Для профиля с Telegram укажите токен в `.env`.

При запуске вне VS Code и Docker задайте `Storage__DatabaseKeyFile` с путём к файлу ключа и `Storage__DatabasePath` с путём к базе в доступном для записи каталоге. Чтобы подключить Telegram, задайте `Telegram__Token`.

### Сборка контейнера и CI

Версии NuGet заданы централизованно в `Directory.Packages.props` и плавают в пределах совместимой основной версии. В CI предупреждения `NU1900`, `NU1903` и `NU1904` прерывают сборку.

Docker использует `mcr.microsoft.com/dotnet/sdk:11.0` для публикации приложения под `linux-x64` и `mcr.microsoft.com/dotnet/runtime:11.0` для запуска готовой DLL. Compose и CI используют `linux/amd64`. При локальной сборке Docker переиспользует слой с восстановленными пакетами при изменениях в исходниках. Для принудительного обновления пакетов в образе добавьте `--no-cache-filter publish` к `docker buildx build`.

CI передаёт в Docker хеш списка разрешённых пакетов приложения для `linux-x64`, включая транзитивные. Если версии меняются, BuildKit заново выполняет восстановление. Слои сохраняются в кэше GitHub Actions. CI загружает собранный образ в локальный Docker и проверяет запуск без root, запись в `/app/data` и шифрование SQLite без доступа к сети. Для релизного тега проверенный образ передаётся между заданиями через артефакт и публикуется с тегами версии и `sha-<commit>`. Тег `latest` получает старшая опубликованная стабильная версия.

## Лицензия

[PolyForm Noncommercial 1.0.0](LICENSE)

## Состояние контейнера

Каждые 30 секунд бот проверяет, что задачи фоновых служб продолжают выполняться и SQLite отвечает на чтение. Docker проверяет свежесть отметки `/tmp/promocodebot.heartbeat` за последние две минуты. Статус `healthy` не подтверждает доступность Game8 или Telegram и не обнаруживает зависание отдельного запроса внутри работающей задачи.
