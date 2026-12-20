# 代码签名政策

> 本文为[英文原文](https://github.com/bor-project/amneziageo/blob/master/CODE_SIGNING.md)的简体中文译文，仅供参考。

> **截至 2026 年 10 月的状态**　代码签名尚未启用，代码签名证书正在签发中。
> 在此之前，Windows 发布版本没有签名，SmartScreen 会提示发布者未知。
> 以下政策说明证书签发后的签名流程。

AmneziaGeo 的 Windows 二进制文件和安装程序通过 SignPath.io 进行代码签名。签名在发布流程中完成，开发者的计算机上不会存放签名密钥。1.5.x 及更早的版本均未签名。

[SignPath.io](https://signpath.io/) 提供免费代码签名服务，[SignPath Foundation](https://signpath.org/) 提供证书。

## 签名范围

[`.github/workflows/release.yml`](.github/workflows/release.yml) 的 Windows 构建步骤生成的以下全部文件都需要签名。

- 安装程序包 `AmneziaGeo-<version>-win-<arch>[-fdd].exe` 及其 Burn 引擎。
- 安装程序包内的 MSI 文件。
- MSI 内的 AmneziaGeo 二进制文件，包括后台服务、系统托盘程序和图形界面。

随安装程序分发的第三方组件保留原供应商的签名。

Linux 软件包和 Android APK 不在本政策范围内。APK 使用自己的上传密钥签名，deb 软件包未签名。

## 角色

| 角色 | 负责人 |
|---|---|
| 作者，可修改源代码 | 仓库所有者 bor |
| 审核人，负责审核外部贡献 | bor |
| 批准人，可批准签名请求 | bor |

GitHub 账号和 SignPath 账号均启用了多因素身份验证。

## 签名条件

只有同时满足以下条件，签名请求才会被接受。

- 请求来自本仓库的 `.github/workflows/release.yml`。
- 工作流基于符合 `refs/tags/v*` 的标签运行。
- 待签名的构建产物由同一次工作流在 GitHub 托管的运行器上生成。

SignPath 通过来源验证强制执行这些条件，其他来源无法提交构建产物。

## 报告问题

如果已签名的版本出现异常行为，或发现无法解释的签名，请在以下地址提交问题。
https://github.com/bor-project/amneziageo/issues.
