# AmneziaGeo 隐私政策

> 本文为[英文原文](https://github.com/bor-project/amneziageo/blob/master/PRIVACY.md)的简体中文译文，仅供参考。

第 2 版，2026 年 10 月 25 日

AmneziaGeo 不设用户账号，不收集遥测数据，也不进行数据分析。本项目不运营自己的服务器，作者不会收到有关你或你的流量的任何信息。程序代码不包含遥测或崩溃报告库。

## 程序与哪些对象交换数据

- 你自行添加的服务器。隧道连接期间，流量通过这些服务器传输。程序会按订阅刷新计划访问订阅链接。
- GitHub（api.github.com、github.com）。程序每天检查几次新版本，也会在你点击“Check for updates”时检查。只有你发起下载时才会下载。
- 你添加的服务器提供的更新服务器。如果你在“Connections → Update server”中选择了该更新服务器，或者你的服务器推荐了它且你未选择其他来源，程序会改用它执行原本通过 GitHub 进行的检查和下载。连接时使用系统信任的证书或你的服务器指定的证书。
- Geo 数据库来源。默认来源是 github.com（Loyalsoldier、runetfreedom 和 jameszeroX 的数据集）和 raw.githubusercontent.com/bor-project/amneziageo-geo。程序按计划每 24 小时检查并下载一次数据库。可以更改这些来源。
- 地区检测服务（www.cloudflare.com/cdn-cgi/trace、api.country.is）。当隧道未连接且图形界面需要选择路由预设时，应用会查询国家或地区代码。返回结果仅包含该代码。
- 测速服务（speed.cloudflare.com）。仅在你主动运行测速时访问。
- DNS over HTTPS（cloudflare-dns.com）。仅在设置中启用后使用。
- 断线原因检查。隧道停止传输流量时，后台服务会在隧道外检查本地网络网关、你的服务器、GitHub 和 Geo 数据库来源，以确定故障原因。

除此之外的网络流量均为你自己的流量。

## 设备上保留的数据

配置、密钥、路由规则、日志和接受条款的记录不会发送到其他地方。存储位置如下。

- Windows 的后台服务使用 C:\ProgramData\AmneziaGeo，图形界面使用 %LOCALAPPDATA%\AmneziaGeo。
- Linux 的后台服务使用 /var/lib/amneziageo，图形界面使用用户个人目录。
- Android 使用应用的私有存储空间。

日志保存在本地 SQLite 数据库中。只有在你发出指令时才会创建诊断压缩包。压缩包保存到你指定的位置，不会上传。

## 卸载

在 Windows 上使用“应用和功能”卸载，在 Linux 上使用软件包管理器卸载。在 Android 上，卸载方式与其他应用相同。卸载会停止后台服务并移除程序文件。
