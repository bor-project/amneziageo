# AmneziaGeo 第三方组件

> 本文为[英文原文](https://github.com/bor-project/amneziageo/blob/master/THIRD-PARTY.md)的简体中文译文，仅供参考。

AmneziaGeo 依照 GPL-3.0 或更高版本分发。构建本程序所用的下列组件均沿用各自作者的许可证。

## 隧道与网络

- amneziawg-go（Amnezia VPN、WireGuard LLC）采用 MIT。
- amneziawg-windows（Amnezia VPN、WireGuard LLC）采用 MIT。
- Wintun 0.14.1（WireGuard LLC）采用 Wintun 预编译二进制文件许可证。
- sing-tun 和 sing（nekohasekai、SagerNet）采用 GPL-3.0 或更高版本。
- gVisor（Google）采用 Apache-2.0。
- wstunnel（Erèbe）采用 BSD-3-Clause。
- Go 和 golang.org/x（Go 作者）采用 BSD-3-Clause。

## 图形界面与后台服务

- .NET（Microsoft、.NET Foundation）采用 MIT。
- Avalonia 12.1 采用 MIT。
- SkiaSharp 3.119 采用 MIT。
- CommunityToolkit.Mvvm 8.4 采用 MIT。
- Microsoft.Data.Sqlite 和 Microsoft.Extensions 10.0 采用 MIT。
- SQLitePCLRaw 3.0 采用 Apache-2.0。SQLite 属于公有领域。
- Serilog 采用 Apache-2.0。
- QRCoder 1.8 采用 MIT。
- ZXing.Net 0.16 采用 Apache-2.0。
- FlashCap 1.12 采用 Apache-2.0。
- Terminal.Gui 2.4 采用 MIT。
- Tmds.DBus.Protocol 0.95 采用 MIT。
- System.Management 和 Microsoft.Diagnostics.Tracing.TraceEvent 采用 MIT。
- AndroidX Camera 和 Core 采用 Apache-2.0 和 MIT。
- 用于制作 Windows 安装程序的 WiX Toolset 5.0 采用 MS-RL。

## Geo 数据库

Geo 数据库不属于程序本身。程序从各个来源下载数据库，使用时须遵守各数据库作者的条款。默认来源均在 GitHub 上，包括 Loyalsoldier/v2ray-rules-dat、runetfreedom/russia-blocked-geosite、runetfreedom/russia-blocked-geoip、jameszeroX/zkeen-ip 和 bor-project/amneziageo-geo。
