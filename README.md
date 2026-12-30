# AmneziaGeo

**English** | [Русский](README.ru.md)

![platform](https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20Android-0078D6)
![engine](https://img.shields.io/badge/engine-AmneziaWG-2E7D32)
![license](https://img.shields.io/badge/license-GPL--3.0-blue)

AmneziaGeo is a cross-platform VPN client for Windows, Linux and Android, with AmneziaWG support. Builds that include Xray also support Xray profiles. Connect to your home or office network and use split tunneling to route selected traffic through your own servers. On Windows, connect to multiple VPN servers at once and choose a server for each routing rule.

**[Download](https://github.com/bor-project/amneziageo/releases) · [Documentation](https://bor-project.github.io/amneziageo/) · [Server](https://github.com/bor-project/amneziageo_server)**

## Features

- Multiple simultaneous VPN connections on Windows, with a main server, reserve servers and per-rule server selection.
- Full and split tunneling by domain, site category, country, IP range or application; domain and country rules update without reconnecting.
- DNS-based domain routing and access to networks behind your servers. Application routing is experimental; see application routing for [Windows](https://bor-project.github.io/amneziageo/windows/menu/routing.html#application-routing), [Linux](https://bor-project.github.io/amneziageo/linux/menu/routing.html#application-routing) and [Android](https://bor-project.github.io/amneziageo/android/menu/routing.html#application-routing).
- Additional AmneziaWG transports: WebSocket, HTTP GET/POST and QUIC with mandatory TLS. See the [proxy documentation](https://bor-project.github.io/amneziageo/windows/menu/proxies.html) for capabilities and limitations.
- SOCKS5 and HTTP proxies for other devices on the local network.
- [VPN configuration settings](https://bor-project.github.io/amneziageo/windows/menu/configurations.html): service port, MTU, IPv6, and revision-based subscription updates.
- Route diagnostics, speed checks and a shared command-line interface.

Windows 7, 10 and 11 (x64 and ARM64), Linux (deb packages for amd64 and arm64), and Android.

On Linux, the console and desktop clients use `amneziawg-go` and the system TUN device. They do not require `amneziawg-dkms`. If an unfinished system update pauses installation, check `sudo dpkg --audit`. If a kernel update failed, check the initrd and GRUB entry before rebooting. Retry the client installation after fixing the system update.

Android releases contain two APKs. Both support phones, tablets, Android TVs and TV boxes:

| Devices | APK filename ending |
| --- | --- |
| Phones, tablets and TVs with 64-bit ARM | `android-arm64.apk` |
| Phones, tablets and TVs with 32-bit ARM | `android-arm.apk` |

Automatic updates select the matching APK, including upgrades from an older universal installation. Universal and x86 builds are reserved for internal testing.

For an [Android TV x86_64 emulator](docs/android-tv-emulator.md), use a native test APK built with `-TvEmulator`.

Installation, configuration, command-line reference and build instructions are on the **[documentation site](https://bor-project.github.io/amneziageo/)**.

Build from source with the .NET SDK selected by [global.json](global.json) (10.0.403 or a later patch in the same feature band).

## Xray profiles

1. Check that **General → About → VPN engines** lists Xray.
2. Open **Configurations → Add**. Use **Paste** for a VLESS link or client JSON from the clipboard, or **Load file** for a client .json file. A VLESS link from 3X-UI works here. Review the name and save the configuration.
3. Start the connection with the power button on the profile card. The agent starts a TUN tunnel automatically. On Android, approve the system VPN request on first use.

Open the profile settings to see the node, protocol and transport, or to change MTU, DNS, IPv6 and routing. The **TUN configuration** page allows a custom JSON overlay on the generated tunnel configuration. Use **DNS → Advanced** for domain sniffing and client FakeDNS. Service port and server FakeDNS are currently unavailable for Xray.

On Windows, turn on **Allow several VPNs** in **Connections → Tunnel**, then use the power button on each profile card. Use the existing routing lists to choose where traffic goes and the VPN priority settings to choose the main server. On Windows 2.3.0.2, Xray can fail its connection check when an AmneziaWG profile is carrying traffic and DNS.

## Server

**[AmneziaGeo Server](https://github.com/bor-project/amneziageo_server)** is a panel for your own AmneziaWG server on Linux: clients with configurations, QR codes and subscriptions, templates, routing by geo databases and domains through other servers, a resolver for the clients. The client reads the geo sources, routing lists and subscription of such a server by itself; any other AmneziaWG server works as well. Installation and setup are on the **[server documentation site](https://bor-project.github.io/amneziageo_server/)**.

## Contact

[bor.project.mail@gmail.com](mailto:bor.project.mail@gmail.com)

## Support the project

Donations via **TRON (TRC20):** `TNHcrYqUv2pUfW7BEzYJyXfVk9wEJrs4FR`.

## License and credits

[GPL-3.0 or later](LICENSE). Built on the [Amnezia VPN](https://github.com/amnezia-vpn) ecosystem; the AmneziaWG engine retains its authors' license. The [terms of use](TERMS.md), the [privacy policy](PRIVACY.md) and the [third-party components](THIRD-PARTY.md) lie in the root of the repository; the application shows them on its first start and under About.

Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/). See the [code signing policy](https://bor-project.github.io/amneziageo/CODE_SIGNING.html) and [privacy policy](https://bor-project.github.io/amneziageo/PRIVACY.html).
