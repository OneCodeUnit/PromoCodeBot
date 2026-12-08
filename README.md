# PromoCodeBot

Telegram-бот для промокодов **Zenless Zone Zero** и **Petit Planet**. Показывает коды из Game8 и присылает новые по подписке. В чате можно скопировать код или открыть страницу активации.

**[Открыть @hoyogamescodebot в Telegram](https://t.me/hoyogamescodebot)** · [Политика конфиденциальности](PRIVACY.md)

## Как пользоваться ботом

1. Откройте личный чат с ботом и нажмите **Запустить** или отправьте `/start`.
2. Чтобы посмотреть коды, нажмите **Все коды** и выберите игру и **Game8**. В карточке указано время последней успешной проверки источника.
3. Чтобы получать новые коды, нажмите **Подписаться**, выберите игру и **Game8**, затем формат **Текст** или **Ссылка** и подтвердите подписку. Если действующие коды уже есть в каталоге, бот пришлёт их после подписки. Подписку на вторую игру можно оформить отдельно.

| Команда | Что делает |
| --- | --- |
| `/start` | Открывает главное меню. |
| `/codes` | Показывает каталог по выбранной игре. |
| `/new` | Показывает последнюю подборку новых кодов по выбранной игре. |
| `/subscribe` | Оформляет подписку. |
| `/subscriptions` | Показывает подписки и позволяет менять формат выдачи для каждой из них. |
| `/notifications` | Задаёт час доставки для всех подписок чата. Часовой пояс указан в меню. |
| `/unsubscribe` | Позволяет отменить подписку или удалить данные чата из базы бота. |

Бот проверяет Game8 раз в день. В режиме **Сразу** новые коды отправляются после того, как бот их найдёт. Для доставки в удобное время выберите целый час в меню `/notifications`.

Страницы источника · [Zenless Zone Zero](https://game8.co/games/Zenless-Zone-Zero/archives/435683) · [Petit Planet](https://game8.co/games/Petit-Planet/archives/636577)

## Как запустить своего бота

Понадобятся Git, Docker с командой `docker compose` и возможность запускать Linux-контейнеры `amd64`. Контейнеру нужен доступ к Game8 и Telegram Bot API.

1. Создайте бота командой `/newbot` у [@BotFather](https://t.me/BotFather) и сохраните выданный токен.
2. Скачайте проект и создайте `.env` из шаблона. Команды ниже подходят для Bash и PowerShell.

   ```sh
   git clone https://github.com/OneCodeUnit/PromoCodeBot.git
   cd PromoCodeBot
   cp .env.example .env
   ```

3. Сгенерируйте ключ командой `openssl rand -hex 32` или выполните `[Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32))` в PowerShell 7. Заполните в `.env` три переменные, подставив свои токен и ключ.

   ```dotenv
   PROMOCODEBOT_IMAGE=promocodebot:local
   TELEGRAM_BOT_TOKEN=<токен от BotFather>
   PROMOCODEBOT_DATABASE_KEY=<сгенерированный ключ>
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
| `PROMOCODEBOT_DATA_VOLUME` | `<имя проекта>_data` | Именованный том с базой и файлами журнала. Укажите его явно, если нужно подключить существующий том. |

Зашифрованная база SQLite хранится в `/app/data/promocodebot.db`, а файлы журнала приложения — в `/app/data/logs/`. При переопределении путей в `.env` оставьте их внутри `/app/data`, чтобы данные сохранялись в постоянном томе. Храните `.env` в закрытом доступе и держите резервную копию ключа отдельно от резервной копии базы. Для доступа к существующей базе нужен тот же ключ.

Чтобы обновить экземпляр, обновите исходники и повторите `docker build` и `docker compose up -d --pull never` с тем же `.env` и томом. Для остановки используйте `docker compose down`. Команда `docker compose down -v` удаляет том вместе с базой и журналами.

Если образ опубликован в GHCR, оставьте `PROMOCODEBOT_IMAGE` закомментированной для тега `latest` или укажите полный адрес образа с нужным тегом. Для запуска и обновления выполните `docker compose pull` и `docker compose up -d`. Образы Linux `amd64` публикуются через CI при отправке релизного тега вида `v1.2.3`.

### Запуск через VPN в сети Caddy

Если HTTP CONNECT-прокси с выходом через VPN доступен в общей Docker-сети Caddy, укажите его адрес в `.env`. В примере `vpn-proxy:3128` — имя и порт прокси в этой сети. Укажите фактические значения вашего сервера.

```dotenv
CADDY_NETWORK=proxy
HTTPS_PROXY=http://vpn-proxy:3128
NO_PROXY=localhost,127.0.0.1
```

Проверьте, что сеть уже существует, и примените оба файла Compose:

```sh
docker network inspect proxy
docker compose -f compose.yaml -f compose.caddy.yaml up -d
docker compose -f compose.yaml -f compose.caddy.yaml logs --tail=100 bot
```

Если сеть называется иначе, используйте её имя и в `.env`, и в `docker network inspect`. Для обновления используйте те же два файла. Для локального образа добавьте `--pull never` к `up`. После запуска проверьте `/start` в Telegram и результат проверки Game8 в журнале. `HTTPS_PROXY` направляет запросы обоих клиентов через VPN-прокси. Сеть Caddy обеспечивает доступ к его адресу.

## Разработка

Для сборки и тестов нужен SDK .NET 11. Исходный код находится в `src/PromoCodeBot`, тесты — в `tests/PromoCodeBot.Tests`.

```sh
dotnet test -c Release
```

В VS Code доступны профили **PromoCodeBot: без Telegram** и **PromoCodeBot: с Telegram (.env)**. Оба используют базу `.local/data/promocodebot.db`. Перед первым запуском создайте каталог `.local/secrets` и запишите отдельный случайный ключ в файл `.local/secrets/database-key`. Для профиля с Telegram укажите токен в `.env`.

При запуске вне VS Code и Docker задайте `Storage__DatabaseKeyFile` с путём к файлу ключа и `Storage__DatabasePath` с путём к базе в доступном для записи каталоге. Чтобы подключить Telegram, задайте `Telegram__Token`.

## Лицензия

[MIT](LICENSE)
