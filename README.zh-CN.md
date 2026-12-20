# AmneziaGeo

[English](README.md) | [Русский](README.ru.md) | **简体中文**

![平台](https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20Android-0078D6)
![引擎](https://img.shields.io/badge/engine-AmneziaWG-2E7D32)
![许可证](https://img.shields.io/badge/license-GPL--3.0-blue)

AmneziaGeo 是一款适用于 Windows、Linux 和 Android 的跨平台 VPN 客户端，基于 WireGuard 的分支 AmneziaWG 开发。连接家庭或办公网络时，可以通过分流让指定的流量经过自己的服务器。在 Windows 上，还可以同时连接多台 VPN 服务器，并为每条路由规则指定服务器。

**[下载](https://github.com/bor-project/amneziageo/releases) · [文档](https://bor-project.github.io/amneziageo/index.zh-CN.html) · [服务端](https://github.com/bor-project/amneziageo_server/blob/master/README.zh-CN.md)**

## 功能

- 在 Windows 上同时建立多个 VPN 连接，设置主服务器和备用服务器，并为每条规则选择服务器。
- 支持全隧道模式，也可以按域名、网站类别、国家或地区、IP 地址范围或应用分流。域名规则与国家或地区规则更新后无需重新连接。
- 根据 DNS 解析结果按域名路由，也可以访问服务器所在的内网。按应用路由仍为实验性功能，详见 [Windows](https://bor-project.github.io/amneziageo/windows/menu/routing.zh-CN.html#application-routing)、[Linux](https://bor-project.github.io/amneziageo/linux/menu/routing.zh-CN.html#application-routing) 和 [Android](https://bor-project.github.io/amneziageo/android/menu/routing.zh-CN.html#application-routing) 文档。
- 还可以通过 WebSocket、HTTP GET/POST 或 QUIC 传输 VPN 流量，均须使用 TLS。功能和限制详见[代理文档](https://bor-project.github.io/amneziageo/windows/menu/proxies.zh-CN.html)。
- 为局域网内的其他设备提供 SOCKS5 和 HTTP 代理。
- 在 [VPN 配置](https://bor-project.github.io/amneziageo/windows/menu/configurations.zh-CN.html)中设置服务端口、MTU 和 IPv6，并根据订阅的修订号更新配置。
- 提供路由诊断、测速和统一的命令行接口。

支持 Windows 7、10 和 11（x64 和 ARM64）、Linux（提供 amd64 和 arm64 的 deb 软件包）以及 Android。

在 Linux 上，命令行客户端和桌面客户端都使用 `amneziawg-go` 和系统的 TUN 设备，无需安装 `amneziawg-dkms`。如果系统更新未完成导致安装暂停，请运行 `sudo dpkg --audit` 检查软件包状态。如果内核更新失败，请在重启前检查 initrd 和 GRUB 启动项。解决系统更新问题后，再次安装客户端。

每个 Android 版本提供两个 APK，均支持手机、平板电脑、Android TV 和电视盒子。

| 设备 | APK 文件名后缀 |
| --- | --- |
| 采用 64 位 ARM 处理器的设备 | `android-arm64.apk` |
| 采用 32 位 ARM 处理器的设备 | `android-arm.apk` |

自动更新会选择与设备匹配的 APK，从旧版通用安装包升级时也一样。通用版和 x86 版仅供内部测试。

安装、配置、命令行参考和源码构建说明见 **[文档网站](https://bor-project.github.io/amneziageo/index.zh-CN.html)**。

从源码构建时，请使用 [global.json](global.json) 指定的 .NET SDK 10.0.403 或同一功能带（feature band）内更新的补丁版本。

## 服务端

**[AmneziaGeo Server](https://github.com/bor-project/amneziageo_server/blob/master/README.zh-CN.md)** 是用于管理自建 Linux AmneziaWG 服务器的面板。可以通过模板生成配置，使用配置文件、二维码或订阅向客户端分发配置，按 Geo 数据库和域名将流量转发至其他服务器，并为客户端提供 DNS 解析。客户端会自动从服务器获取 Geo 数据源、路由列表和订阅信息，也可以连接其他 AmneziaWG 服务器。安装和配置步骤见 **[服务端文档](https://bor-project.github.io/amneziageo_server/index.zh-CN.html)**。

## 联系方式

[bor.project.mail@gmail.com](mailto:bor.project.mail@gmail.com)

## 支持项目

可通过 **TRON (TRC20)** 捐赠，收款地址为 `TNHcrYqUv2pUfW7BEzYJyXfVk9wEJrs4FR`。

## 许可证与致谢

本项目采用 [GPL-3.0 或更高版本](LICENSE)许可证，基于 [Amnezia VPN](https://github.com/amnezia-vpn) 生态开发。AmneziaWG 引擎沿用原作者的许可证。[使用条款](TERMS.zh-CN.md)、[隐私政策](PRIVACY.zh-CN.md)和[第三方组件清单](THIRD-PARTY.zh-CN.md)位于仓库根目录。应用会在首次启动时显示这些内容，之后也可在“关于”中查看。

[SignPath.io](https://signpath.io/) 提供免费代码签名服务，[SignPath Foundation](https://signpath.org/) 提供证书。详见[代码签名政策](https://bor-project.github.io/amneziageo/CODE_SIGNING.zh-CN.html)和[隐私政策](https://bor-project.github.io/amneziageo/PRIVACY.zh-CN.html)。
