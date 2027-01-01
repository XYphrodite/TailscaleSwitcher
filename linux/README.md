# Ubuntu x64 · предварительная версия

Для сервера достаточно `tss`, Tailscale с интерфейсом `tailscale0` и `sing-box` (проверено с 1.14.4). Для окна нужны также WebKitGTK 4.1 и libnotify. Установка Tailscale, вход в сеть и настройка разрешений остаются за администратором. Не запускайте графическое окно от root.

## Сборка из корня репозитория

Нужен .NET 10 SDK. На Linux собирайте проекты по отдельности: в основном решении также есть WPF.

```bash
dotnet publish src/TailscaleSwitcher.Cli -c Release -r linux-x64 --self-contained true -o artifacts/linux-x64
dotnet publish src/TailscaleSwitcher.Photino -c Release -r linux-x64 --self-contained true -o artifacts/desktop-linux
dotnet test tests/TailscaleSwitcher.Core.Tests
```

Для Windows у Photino замените `linux-x64` на `win-x64` и используйте отдельный каталог. `TailscaleSwitcher.Desktop --check-ui` открывает и закрывает окно после проверки отрисовки. Окно показывает статус, управляет выбором exit-node и на Linux — установленной службой. Редактора маршрутов в окне пока нет.

## Команды

- `tss status` — адрес, состояние Tailscale и список exit-node. Звёздочка означает выбранный узел.
- `tss exit 100.80.1.2` / `tss exit off` — выбрать или отключить exit-node через `tailscale set`. Нужны разрешения Tailscale. Это системная настройка, независимая от профиля sing-box. Не совмещайте exit-node и TUN без отдельной проверки таблиц маршрутов.
- `tss check /etc/tailscale-switcher/settings.json` — проверить настройки и вызвать `sing-box check`, не меняя сеть.
- `tss run /etc/tailscale-switcher/settings.json` — работать на переднем плане до SIGINT/SIGTERM. Для TUN требуются права на управление сетью. Обе команды принимают `--sing-box /абсолютный/путь` вместо `/usr/bin/sing-box`.

## Настройки

Скопируйте `settings.example.json` в приватный файл **вне репозитория** с правами `0600`. Укажите реальные адреса Tailscale и разные пароли, пустые пароли намеренно не принимаются. Секреты передаются sing-box через stdin. Не сохраняйте их в аргументах запуска или unit-файле.

- `ClientProfile` — имя профиля в `Routing.Profiles` или `null` для отключения клиента. `Node` — IPv4 удалённого relay, `Username` и `Password` должны совпадать с его настройками.
- `AllTraffic: false` — выбираются `Apps` (имя процесса или абсолютный путь) и `Hosts` (домен с поддоменами, `full:host`, IP, CIDR). При `true` используйте `BypassApps` и `BypassHosts` для исключений. Подключённые подсети и системные маршруты Tailscale имеют приоритет.
- `RelayEnabled` включает приём SOCKS5 на `Routing.Relay.Listen` (собственный Tailscale IPv4). Ограничьте входящий доступ правилами tailnet. `Upstream`: `direct`, `http://127.0.0.1:10809` или `socks5://127.0.0.1:10808`. Входящие запросы relay обрабатываются до клиентских правил. При локальном внешнем прокси исключите его процесс из клиентского туннеля.
- `DirectOnFailure` задаётся отдельно для каждого профиля и relay. По умолчанию недоступный узел не заменяется прямым выходом. При `true` после двух неудачных проб трафик идёт напрямую **с раскрытием внешнего IP**; успешная проба возвращает выбранный узел. Проверяется доступность `https://www.gstatic.com/generate_204` через узел (можно задать верхнеуровневый `ProbeUrl` с HTTPS). Недоступность самого сайта тоже считается сбоем. Только при таком режиме используется API sing-box на случайном порту loopback с одноразовым паролем.

Это не системная блокировка утечек: пока служба выключена, перезапускается или ещё не подняла TUN, обычные маршруты остаются активны. На удалённой машине сначала обеспечьте резервный доступ.

## Запуск до входа пользователя

Шаблон `tailscale-switcher.service` рассчитан на полный каталог публикации CLI в `/opt/tailscale-switcher/` и файл `/etc/tailscale-switcher/settings.json` владельца root. Исполняемые файлы и каталог должны быть недоступны на запись обычным пользователям. После успешного `tss check` администратор может установить unit в `/etc/systemd/system/`, выполнить `systemctl daemon-reload` и `systemctl enable --now tailscale-switcher.service`. Отключение: `systemctl disable --now tailscale-switcher.service`. Проверка: `systemctl status tailscale-switcher.service`. Запуск и перезапуск из окна зависят от прав systemd.

## Изолированный тест

```bash
unshare -Urn python3 tests/linux_smoke.py artifacts/linux-x64/tss /usr/bin/sing-box
```

Нужны пользовательские и сетевые пространства имён, `/dev/net/tun`, `iproute2`, `util-linux`, `openssl` и `curl`. Тест создаёт две изолированные сети, поднимает настоящие sing-box и проверяет источники HTTP-запросов, отказ удалённого узла, возврат, выборочные правила и остановку. Интерфейсы `tailscale0` в стенде — виртуальные пары, не реальные соединения с tailnet. Загрузку через systemd, DNS и смену exit-node на реальной Ubuntu нужно проверять отдельно.
