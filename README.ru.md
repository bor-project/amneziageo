# AmneziaGeo

[English](README.md) | **Русский**

![platform](https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20Android-0078D6)
![engine](https://img.shields.io/badge/engine-AmneziaWG-2E7D32)
![license](https://img.shields.io/badge/license-GPL--3.0-blue)

AmneziaGeo - кроссплатформенный VPN-клиент для Windows, Linux и Android с поддержкой AmneziaWG. В сборках с ядром Xray можно также подключаться по профилям Xray. Подключайтесь к домашней или рабочей сети и направляйте выбранный трафик через свои серверы с помощью раздельного туннелирования (split tunneling). На Windows можно подключить несколько VPN одновременно и выбрать сервер для каждого правила маршрутизации.

**[Скачать](https://github.com/bor-project/amneziageo/releases) · [Документация](https://bor-project.github.io/amneziageo/index.ru.html) · [Сервер](https://github.com/bor-project/amneziageo_server/blob/master/README.ru.md)**

## Возможности

- Несколько VPN одновременно на Windows: основной и резервные серверы, выбор сервера для каждого правила.
- Полный и раздельный туннель по доменам, категориям сайтов, странам, диапазонам IP и приложениям; правила доменов и стран обновляются без переподключения.
- Маршрутизация доменов по DNS и доступ к сетям за серверами. Маршрутизация приложений экспериментальная; подробности - в разделе маршрутизации для [Windows](https://bor-project.github.io/amneziageo/windows/menu/routing.ru.html#маршрутизация-приложений), [Linux](https://bor-project.github.io/amneziageo/linux/menu/routing.ru.html#маршрутизация-приложений) и [Android](https://bor-project.github.io/amneziageo/android/menu/routing.ru.html#маршрутизация-приложений).
- Дополнительные транспорты AmneziaWG: WebSocket, HTTP GET/POST и QUIC с обязательным TLS. Возможности и ограничения - в [документации прокси](https://bor-project.github.io/amneziageo/windows/menu/proxies.ru.html).
- SOCKS5- и HTTP-прокси для других устройств в локальной сети.
- [Настройки VPN-конфигурации](https://bor-project.github.io/amneziageo/windows/menu/configurations.ru.html): порт сервисов, MTU, IPv6 и обновление конфигураций по подписке.
- Диагностика маршрутов, проверка скорости и единый интерфейс командной строки.

Windows 7, 10 и 11 (x64 и ARM64), Linux (пакеты deb для amd64 и arm64) и Android.

В Linux консольный и графический клиенты работают через `amneziawg-go` и системный TUN. Устанавливать `amneziawg-dkms` для них не требуется. Если установка остановилась из-за незавершённого обновления системы, проверьте `sudo dpkg --audit`. При ошибке обновления ядра проверьте initrd и запись GRUB до перезагрузки. После исправления повторите установку.

Для Android публикуются два APK. Оба поддерживают телефоны, планшеты, телевизоры Android TV и ТВ-приставки:

| Устройства | Окончание имени APK |
| --- | --- |
| Телефоны, планшеты и ТВ с 64-битной ARM | `android-arm64.apk` |
| Телефоны, планшеты и ТВ с 32-битной ARM | `android-arm.apk` |

Автообновление выбирает подходящий APK, в том числе после установки прежнего universal. Universal и x86-сборки остаются только для внутреннего тестирования.

Для [эмулятора Android TV x86_64](docs/android-tv-emulator.md) собирайте нативный тестовый APK с параметром `-TvEmulator`.

Установка, настройка, команды CLI и сборка из исходников - на **[сайте документации](https://bor-project.github.io/amneziageo/index.ru.html)**.

Для сборки из исходников нужен .NET SDK из [global.json](global.json): 10.0.405 или более новый патч той же feature band.

## Профили Xray

1. Убедитесь, что в **Общие → О приложении → Движки VPN** указан Xray.
2. Откройте **Конфигурации → Добавить**. Для ссылки VLESS или текста клиентского JSON выберите **Вставить**, для клиентского файла .json — **Загрузить файл**. Подходит в том числе ссылка VLESS из 3X-UI. Проверьте имя и сохраните конфигурацию.
3. Нажмите кнопку питания на карточке профиля. Агент автоматически запустит туннель TUN. На Android при первом подключении подтвердите системный запрос VPN.

В настройках профиля можно посмотреть узел, протокол и транспорт, изменить MTU, DNS, IPv6 и маршрутизацию. На странице **Конфигурация TUN** можно дополнить настройки туннеля своим JSON. В разделе **DNS → Дополнительно** доступны распознавание доменов и клиентский FakeDNS. Порт сервисов и серверный FakeDNS для Xray пока недоступны.

На Windows включите **Разрешить несколько VPN** в **Подключения → Туннель**, затем нажмите кнопку питания на каждой карточке. Направление трафика задаётся в списках маршрутизации, а основной сервер выбирается в настройках приоритета VPN. В Windows 2.3.0.2 Xray может не пройти проверку подключения, если трафик и DNS уже обслуживает профиль AmneziaWG.

## Сервер

**[AmneziaGeo Server](https://github.com/bor-project/amneziageo_server/blob/master/README.ru.md)** - панель управления своим сервером AmneziaWG на Linux: клиенты с конфигурациями, QR-кодами и подписками, шаблоны, маршрутизация по гео-базам и доменам через другие серверы, резолвер для клиентов. Гео-источники, списки маршрутизации и подписку такого сервера клиент читает сам; любой другой сервер AmneziaWG тоже подходит. Установка и настройка - на **[сайте документации сервера](https://bor-project.github.io/amneziageo_server/index.ru.html)**.

## Связь с автором

[bor.project.mail@gmail.com](mailto:bor.project.mail@gmail.com)

## Поддержать проект

Пожертвования через **TRON (TRC20):** `TNHcrYqUv2pUfW7BEzYJyXfVk9wEJrs4FR`.

## Лицензия и благодарности

[GPL-3.0 или новее](LICENSE). Проект построен на экосистеме [Amnezia VPN](https://github.com/amnezia-vpn); движок AmneziaWG используется на условиях лицензии его авторов. [Условия использования](TERMS.ru.md), [конфиденциальность](PRIVACY.ru.md) и [сторонние компоненты](THIRD-PARTY.ru.md) лежат в корне репозитория; приложение показывает их при первом запуске и в разделе «О приложении».

Бесплатная подпись кода предоставлена [SignPath.io](https://signpath.io/), сертификат - [SignPath Foundation](https://signpath.org/). Подробнее: [политика подписи кода](https://bor-project.github.io/amneziageo/CODE_SIGNING.html) на английском языке и [политика конфиденциальности](https://bor-project.github.io/amneziageo/PRIVACY.ru.html).
