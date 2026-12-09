# 🧹 DeepCleaner

> 一款基于 C# / WinUI 3 / Windows App SDK 开发的现代、安全、纯粹的开源 Windows 深度清理工具。

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11-blue?logo=windows)]()
[![Tech](https://img.shields.io/badge/Tech-C%23%20%7C%20WinUI%203-purple)]()
[![License](https://img.shields.io/badge/License-MIT-green)]()
[![Version](https://img.shields.io/badge/Version-v1.0.0-brightgreen)]()

## 📖 关于项目

**DeepCleaner** 是由一个 11 岁的独立开发者（Lava-Nick）发起并维护的开源清理工具。

市面上的清理软件往往夹带私货、弹窗广告，或者采用极其暴力的底层强删，极易导致 Windows 更新组件损坏、蓝屏甚至系统崩溃。**DeepCleaner 的初心是：绝对安全、完全免费、界面现代。**

我们没有花里胡哨的会员，也没有任何流氓捆绑，只为给你提供一个**干净、纯粹、点一下就能释放空间的工具**。

## ✨ 核心特性

- 🛡️ **极致安全底线**：绝不触碰 `WinSxS` 等核心系统组件，清理更新缓存前会自动接管并恢复 `wuauserv` 服务，防止系统组件循环更新。
- 🧠 **智能进程接管**：如果扫描到占用文件的软件（如浏览器），会提示用户一键结束进程，确保垃圾文件被彻底清理。
- 🎨 **现代化 WinUI 3 界面**：采用微软最新的 Fluent Design 设计语言，支持云母（Mica）和亚克力（Acrylic）沉浸式背景。
- 🗑️ **精准深度清理**：
  - Windows 临时文件 (`C:\Windows\Temp` 等)
  - DirectX 着色器 / NVIDIA 显卡缓存
  - Windows 更新下载缓存（默认不勾选，高危隔离）
  - 缩略图缓存
  - 智能匹配 AppData 软件缓存

---

## 🚨 安装前必读（重要！）

由于本软件为个人开发者开源项目，未购买昂贵的商业代码签名证书，Windows 默认会拦截 `.msix` 的安装。请大佬们根据您的 Windows 版本，花 1 分钟完成以下设置：

**第一步：开启“开发人员模式”（必做）**
打开 `设置` -> `隐私和安全性` -> `开发者选项` -> 将 **“开发人员模式”** 开关打开。

**第二步：根据你的系统版本选择操作**

🟢 **如果你使用的是 Windows 专业版 / 企业版（使用组策略）：**
1. 按 `Win + R`，输入 `gpedit.msc` 并回车。
2. 依次展开：`计算机配置` -> `管理模板` -> `Windows 组件` -> `应用程序包部署`。
3. 在右侧找到并双击 **“允许所有受信任的应用安装”**，选择 **“已启用”**，点击确定。
4. 以管理员身份打开 CMD，运行 `gpupdate /force` 刷新策略。

🔵 **如果你使用的是 Windows 家庭版（使用 PowerShell）：**
1. 右键点击“开始”菜单，选择 **“Windows 终端 (管理员)”** 或 **“Windows PowerShell (管理员)”**。
2. 复制并运行以下两条命令（直接回车）：
```powershell
Set-ItemProperty -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock" -Name "AllowAllTrustedApps" -Value 1 -Type DWord
Set-ItemProperty -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock" -Name "AllowDevelopmentWithoutDevLicense" -Value 1 -Type DWord
