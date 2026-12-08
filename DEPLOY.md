# Развёртывание FunAndChecks

Бэкенд (ASP.NET, .NET 10) + PostgreSQL + собственный почтовый сервер (Postfix) + Caddy (авто-HTTPS).
Всё поднимается через `docker compose`. Письма (подтверждение почты и сброс пароля) уходят
через свой Postfix — без внешних сервисов и лимитов.

---

## 1. Предварительные требования

- Docker + Docker Compose
- Домен (далее `example.ru`) и доступ к его DNS
- VPS со статическим IP и **возможностью настроить PTR (rDNS)** — иначе письма будут попадать в спам
- Открытые порты: `80`, `443` (веб) и `25` исходящий (для отправки почты — у некоторых хостеров закрыт, нужно попросить открыть)

---

## 2. Секреты

Секреты **не лежат в репозитории**. Шаблон — [`FunAndChecks/secrets.template.json`](FunAndChecks/secrets.template.json).

### Для compose (прод)
Скопируйте шаблон в **корень репозитория** как `secrets.json` и оставьте там как минимум `InitialAdmins`
(остальное в проде передаётся через переменные окружения из `.env`):

```jsonc
{
  "InitialAdmins": [
    {
      "FirstName": "Super", "LastName": "Admin",
      "Email": "you@example.ru", "Password": "СИЛЬНЫЙ_ПАРОЛЬ",
      "Color": "#3366FF", "Letter": "S", "IsSuperAdmin": true
    }
  ]
}
```

Файл монтируется в контейнер только для чтения (`./secrets.json:/app/secrets.json:ro`).

> **Важно:** пароль администратора должен быть **не короче 6 символов** — сидер работает
> в режиме fail-fast: при ошибке создания учётной записи (например, слабый пароль)
> приложение при старте завершится с ошибкой (с `restart: always` — цикл перезапусков).
> Подробности — в логах контейнера.

### Переменные окружения compose — файл `.env` в корне

```dotenv
POSTGRES_DB=funandchecks
POSTGRES_USER=funandchecks
POSTGRES_PASSWORD=СГЕНЕРИРУЙТЕ
API_INTERNAL_PORT=8080

JWT_KEY=ДЛИННЫЙ_СЛУЧАЙНЫЙ_СЕКРЕТ_МИН_64_СИМВОЛА   # HS512
JWT_ISSUER=FunAndChecks
JWT_AUDIENCE=FunAndChecksClient

APP_DOMAIN=example.ru          # домен фронтенда/API (для CORS и Caddy)
MAIL_DOMAIN=example.ru         # домен отправителя писем (noreply@example.ru)

# Разные случайные значения, минимум 32 символа каждое.
MONITORING_PROXY_KEY=СГЕНЕРИРУЙТЕ
METRICS_SCRAPE_KEY=СГЕНЕРИРУЙТЕ
GRAFANA_BOOTSTRAP_PASSWORD=СГЕНЕРИРУЙТЕ
GRAFANA_SECRET_KEY=СГЕНЕРИРУЙТЕ

# Необязательно: VAPID-ключи для Web Push уведомлений (если не заданы, push отключён).
# WEBPUSH_SUBJECT=mailto:noreply@example.ru
# WEBPUSH_PUBLIC_KEY=
# WEBPUSH_PRIVATE_KEY=
```

> `JWT_KEY` для HS512 должен быть не короче 64 байт. Сгенерировать: `openssl rand -base64 64`.

#### Web Push (VAPID-ключи, необязательно)

Для доставки браузерных push-уведомлений сгенерируйте пару VAPID-ключей (например, через Node.js:
`npx --yes web-push generate-vapid-keys`) и пропишите в `.env` (или в `secrets.json` → `WebPush`):
- `WEBPUSH_SUBJECT` — контактный `mailto:` адрес или `https://example.ru`
- `WEBPUSH_PUBLIC_KEY` — публичный VAPID-ключ (base64url)
- `WEBPUSH_PRIVATE_KEY` — приватный VAPID-ключ (base64url)

Если переменные не заданы, приложение запускается в обычном режиме с отключённым Web Push.

### Для локальной разработки через IDE
Положите `secrets.json` рядом с проектом — `FunAndChecks/secrets.json` (он в `.gitignore`),
заполнив все секции из шаблона (ConnectionStrings, Jwt:Key, Smtp, InitialAdmins).
Альтернатива — `dotnet user-secrets` (проект уже имеет `UserSecretsId`).

---

## 3. Настройки DNS

Пусть IP сервера — `203.0.113.10`, домен — `example.ru`.

| Тип   | Имя                          | Значение                                   | Зачем |
|-------|------------------------------|--------------------------------------------|-------|
| A     | `example.ru`                 | `203.0.113.10`                             | сайт/API |
| A     | `mail.example.ru`            | `203.0.113.10`                             | имя почтового хоста |
| MX    | `example.ru`                 | `10 mail.example.ru.`                       | приём (для совместимости/DMARC) |
| TXT   | `example.ru`                 | `v=spf1 a mx ip4:203.0.113.10 -all`         | SPF: кто вправе слать почту |
| TXT   | `_dmarc.example.ru`          | `v=DMARC1; p=quarantine; rua=mailto:postmaster@example.ru` | DMARC-политика |
| TXT   | `mail._domainkey.example.ru` | публичный DKIM-ключ (см. ниже)              | DKIM-подпись |
| PTR   | (у хостера, не в зоне домена) | `203.0.113.10 → mail.example.ru`           | rDNS, критично для доставляемости |

**PTR/rDNS** настраивается в панели VPS-провайдера (обратная зона), а не в DNS домена.

### Где взять DKIM-ключ
Postfix-контейнер генерирует ключ при первом старте (`DKIM_AUTOGENERATE=1`). После `docker compose up`:

```bash
# образ кладёт ключ плоско: /etc/opendkim/keys/<MAIL_DOMAIN>.txt
docker exec funandchecks-mail sh -c 'cat /etc/opendkim/keys/*.txt'
```

Выведет TXT-запись вида `mail._domainkey ... v=DKIM1; k=rsa; p=...`. Значение собирается из
кусков в кавычках (склейте их без пробелов) и кладётся в TXT-запись `mail._domainkey.example.ru`.
Если ключа по пути нет — посмотрите фактическую структуру `docker exec funandchecks-mail ls -laR /etc/opendkim/keys`
и логи `docker compose logs mail | grep -i dkim` (там же сразу печатается готовая запись).
Ключ сохраняется в томе `maildkim`, поэтому при перезапусках не меняется.

> Caddy сам получает TLS-сертификат для `APP_DOMAIN` (Let's Encrypt) — отдельных DNS-записей для HTTPS не нужно, только A-запись.

---

## 4. Запуск

`caddy_net`, через которую Caddy проксирует трафик в API, объявлена в compose как
`external` — создайте её заранее (один раз на хост):

```bash
docker network create caddy_net
```

```bash
docker compose up -d --build
```

При старте API:
- применяет миграции БД автоматически;
- создаёт роли и однократно добавляет стартовых админов из `InitialAdmins` при первичной настройке пустой базы. В существующей БД изменение этой секции не выдаёт роль повторно.

> Сидинг работает в режиме fail-fast: любая некорректная запись в `InitialAdmins`
> (слабый пароль, email студента, дубликат) прерывает применение миграций и старт
> контейнера с явной ошибкой в логах — исправьте конфиг и перезапустите.

Проверка: `https://example.ru/health` и документация API на `https://example.ru/scalar`.

### Обновление работающего приложения

**При первом обновлении с мониторингом сначала сохраните старые файлы Serilog
из существующего контейнера.** Они могли находиться в `/logs` без постоянного
тома и исчезнут после пересоздания контейнера. Порядок сохранения, импорта и
запуска Grafana описан в [docs/observability.md](docs/observability.md).
После добавления новых томов и сервисов выполните полный `docker compose up -d`
вместо обновления одного API с `--no-deps`.

`docker compose up -d --build` собирает файлы из текущей папки, но не получает новые
коммиты из Git. Перед повторным выкатом обновите серверный checkout из `main`:

```bash
git status --short
git switch main
git pull --ff-only origin main
git rev-parse --short HEAD
docker compose build funandchecks-api
docker compose up -d --no-deps --force-recreate funandchecks-api
```

Выполняйте команды по порядку и продолжайте только после успешного завершения предыдущей.
Если Git сообщает о локальных изменениях или расходящейся истории, сначала сохраните
эти изменения и разрешите ситуацию; принудительный сброс для обновления не нужен.
Если сборка завершилась ошибкой, перезапуск контейнера продолжит использовать прежний образ.

После выката проверьте наличие посещаемости без входа в аккаунт (замените домен своим):

```bash
curl -s -o /dev/null -w '%{http_code}\n' https://example.ru/api/me/attendance/subjects
curl -fsS https://example.ru/css/app.css | grep -Fq '.attendance-page'
```

Первый запрос должен вернуть `401`: маршрут существует и требует входа. `404` означает,
что опубликованное приложение не содержит этот маршрут. Вторая команда должна завершиться
с кодом `0`: опубликованы стили посещаемости. Проверка `/health` сама по себе не подтверждает,
что запущена обновлённая версия. При расхождении проверьте папку сборки, логи её завершения
и образ, из которого запущен `funandchecks-api`.

---

## 5. Резервные копии БД

Ручка (только супер-админ):

```
POST /api/admin/backup
```

Делает `pg_dump -Fc` в каталог `Backup:Directory` (в контейнере `/app/backups`, том `backups`).
Скопировать дампы на хост:

```bash
docker cp funandchecks-api:/app/backups ./db-backups
```

Автоматизация по расписанию — обычным `cron` на хосте, дёргающим эндпоинт с токеном супер-админа,
либо `docker exec funandchecks-api pg_dump ...` напрямую.

Аватары и значки достижений вместе с готовыми анимациями хранятся в БД и входят в обычный
дамп. Временные исходники редактора находятся в томе `media-temp` и не требуют резервного
копирования. Они очищаются после сохранения, отмены или истечения 20 минут.

Образ содержит FFmpeg/ffprobe с WebP и H.264. API и обработчик запускаются от `app`.
Перед первым запуском обновлённого контейнера `docker compose up -d --build` выполняет
разовый `app-volume-init`, который назначает этому пользователю права на существующие
тома бэкапов, временных медиа и ключей Data Protection. При обновлении командой
`--no-deps` сначала выполните `docker compose run --rm app-volume-init`, иначе старый
том, принадлежащий root, может остаться недоступным для записи.

Для запуска вне Docker нужны `ffmpeg` и `ffprobe` в `PATH`; их пути можно задать через
`ProfileMedia:FfmpegPath` и `ProfileMedia:FfprobePath`, а закрытый временный каталог — через
`ProfileMedia:TemporaryDirectory`. При отсутствии обработчика обычные профили работают,
а редактор сообщает о недоступности обработки.

Обработка ограничена двумя одновременными процессами, 60 секундами и 512 МиБ памяти на
процесс; API-контейнер — 2 ГиБ. Временное хранилище ограничено 1 ГиБ и двумя сессиями на
пользователя. Лимиты можно изменить в секции `ProfileMedia`; готовый файл всегда ограничен
2 МБ, исходник — 20 МБ, выбранная анимация — 10 секундами.

---

## 6. Локальная разработка через IDE

Можно запускать бэкенд из IDE и фронтенд отдельно (не обязательно весь `compose`):

1. Поднимите только БД: `docker compose up -d db` (или свой локальный PostgreSQL) и пропишите
   `ConnectionStrings:DefaultConnection` в `FunAndChecks/secrets.json`.
2. Запустите API из IDE (профиль `http`/`https`, окружение `Development`).
3. **CORS**: в `Development` бэкенд разрешает запросы с любого origin (с учётными данными),
   поэтому фронт на `http://localhost:5173` и т.п. ходит к API без правок. В проде список
   разрешённых origin задаётся в `Cors:AllowedOrigins` (compose выставляет туда `https://APP_DOMAIN`).
4. Документация и пробные запросы: `https://localhost:7169/scalar`, спецификация — `/openapi/v1.json`.
5. Почта без SMTP: если `Smtp:Host` пуст, отправка пропускается с общим предупреждением;
   коды и содержимое писем в лог не записываются. Для проверки регистрации настройте
   SMTP либо используйте перехватывающий отправитель в интеграционных тестах.

---

## 7. Доставляемость почты — чек-лист

- [ ] PTR (rDNS) указывает на `mail.example.ru`
- [ ] SPF, DKIM, DMARC добавлены и проверены (`https://www.mail-tester.com`)
- [ ] Исходящий порт 25 открыт хостером
- [ ] `Smtp__FromEmail` на домене `MAIL_DOMAIN`

Если письма всё же не уходят из контейнера на `587` без TLS — переключите на STARTTLS
(`Smtp__UseStartTls=true`) или порт `25`; для внутренней сети compose обычно достаточно plain `587`.
