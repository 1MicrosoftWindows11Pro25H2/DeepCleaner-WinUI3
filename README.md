# DeepCleaner 🧹
> 基于 WinUI 3 & C# 开发的绝对安全 Windows 深度清理工具。
> 开发者：Lava-Nick (张子和)

## ✨ 特性
- **绝对安全**：严格遵循白名单机制，绝不触碰 Windows Update 核心组件，绝不暴力夺取权限。
- **现代 UI**：采用 Fluent Design 和 WinUI 3 架构，支持深色模式。
- **智能缓存**：精准识别 Chrome、Edge、Discord 等软件缓存，只删文件不删目录。

## 🚀 如何安装
1. 去 [Releases](../../releases) 页面下载最新版本的 `DeepCleaner.zip`。
2. 解压后，双击 `.cer` 证书文件，选择“安装证书” -> “本地计算机” -> “将所有的证书都放入下列存储” -> “受信任的根证书颁发机构”。
3. 双击 `.msix` 文件即可完成安装。

## 🛡️ 安全声明
本工具不包含任何强制提权或破坏系统底层ACL的代码。