# HHub 功能型插件库

适用于 Windows 11 x64。HHub 1.0 安装版默认离线安装系统监测、外设发现和手机远控。

| 插件 | 版本 | 源码 |
| --- | --- | --- |
| 系统监测 | 0.1.8 | [查看](source/plugins/Hhub.SystemMonitor) |
| 外设发现 | 0.1.5 | [查看](source/plugins/Hhub.DeviceDiscovery) |
| 手机远控 | 1.0.8 | [查看](source/plugins/Hhub.PhoneRemote) |
| Windows 设置 | 1.0.6 | [查看](source/plugins/Hhub.WindowsSettings) |

[HHub 1.0 功能插件安装包](https://github.com/shengerq/HHub-Function-Plugins/releases/tag/v1.0.0) · [历史安装包](https://github.com/shengerq/HHub-Function-Plugins/releases/tag/v2026.11.28) · [插件目录](catalog.json)

构建时，在本仓库根目录准备名为 `HHub` 的主体 v1.0.0 源码。从该 checkout 运行 `HHub/tools/Pack-Sdk.ps1 -OutputDirectory source/.packages`，然后在 `source` 下使用 .NET 11.0.100 运行对应项目的 `dotnet publish -c Release`。
