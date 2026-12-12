# AeroClean

> 轻于云，灵动于界 —— 极简零依赖 Windows 系统盘清理与大文件分析工具（Aero Studio 出品）

**AeroClean** 是一款面向 Windows 10 / 11 的轻量级单文件桌面清理工具：体积仅 **~446 KB**，基于系统自带的 `.NET Framework 4.8` 构建，**无需安装任何运行库、双击即用、纯本地运行、零广告、零隐私追踪**。

## ✨ 核心特性

- **极简黑白灰 × iOS Liquid Glass 界面**：悬浮圆角玻璃卡片、背景银白柔光呼吸漂移、鼠标跟随聚光灯、3D 立体按压按钮与旋转竖条开关。
- **动态系统盘识别**：自动检测系统盘符，实时展示容量环形仪表盘与净释放空间。
- **智能自动探测（有才显示，不干扰普通用户）**：
  - **日常通用清理**：系统盘回收站（仅清系统盘）、用户与系统临时文件（自动保护近 10 分钟新建/修改的文件与新建目录、软链接）、CBS 系统安装日志（自动暂停/恢复 `TrustedInstaller`）、WER 错误报告与崩溃转储、缩略图与 DirectX 缓存、Windows 传递优化缓存、Windows 更新下载缓存。
  - **主流浏览器缓存**：自动检测 Edge / Chrome / Firefox / Brave 全配置目录，清理前若在运行会弹窗询问是否关闭。
  - **显卡着色器缓存**：自动检测 NVIDIA / AMD / Intel 着色器缓存。
  - **微信 / QQ 纯缓存**：自动识别系统盘数据目录，仅清 `Cache / Temp / nt_temp` 等临时缓存。
  - **开发工具缓存**：自动检测 `uv / pnpm / npm / yarn / pip`（未安装则自动隐藏）。
- **进阶可选清理（默认不勾选，执行前二次确认）**：
  - 旧驱动安装包子目录与闲置重复驱动包（严格匹配安装包子目录结构，执行前弹窗确认具体路径）
  - `Windows.old` 旧版系统备份清理
  - 旧系统还原点清理（严格保留最新 1 个）
  - 关闭休眠并移除 `hiberfil.sys`（随时可用 `powercfg /h on` 恢复）
  - DISM 系统组件瘦身（WinSxS）
- **大文件分析**：独立标签页扫描系统盘 Top 80 大文件（可自定义阈值，默认跳过系统核心目录），支持一键定位文件夹与安全移入回收站。

## 🛡️ 安全边界

AeroClean 绝不触碰：
- 个人文档、桌面、下载目录、游戏存档
- 微信 / QQ 聊天记录、图片、视频、语音与接收文件
- 浏览器 Cookie、登录态、书签与密码
- 系统注册表与 Prefetch（注：进阶项 `Windows.old` 清理调用系统 `cleanmgr` 时会临时写入 `StateFlags0099`，并在结束后自动恢复原值或移除）

## 🚀 使用方式

1. 前往 [Releases](https://github.com/zhengguoguo58-max/AeroClean/releases) 下载 `AeroClean.exe`。
2. 双击运行，在 UAC 提示中点击「是」授予管理员权限即可使用。

## 🛠️ 从源码构建

需要 .NET 8 SDK（自动拉取 `.NET Framework 4.8` 引用程序集）：

```powershell
dotnet build AeroClean.csproj -c Release -p:DebugType=None -p:DebugSymbols=false
```

生成文件位于 `bin\Release\net48\AeroClean.exe`。

## 🙏 致谢

- UI 旋转开关灵感来自 [Uiverse.io by Praashoo7](https://uiverse.io/Praashoo7/angry-starfish-78)（MIT License）
- 3D 按压按钮灵感来自 [Uiverse.io by cssbuttons-io](https://uiverse.io/cssbuttons-io/evil-monkey-41)（MIT License）
