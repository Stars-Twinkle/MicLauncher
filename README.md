# MicLauncher

一个使用 **Windows App SDK / WinUI 3** 编写的 Minecraft Java 版启动器。界面直接使用 Windows 11 原生 Fluent 控件：`NavigationView`、`ContentDialog`、`InfoBar`、`SelectorBar`、`ProgressRing`、`ToggleSwitch` 与 Mica 背景，不通过网页或自绘控件模拟系统界面。

![主页](docs/home.png)

![下载页](docs/download.png)

## 功能

- **Microsoft 正版登录**
  - OAuth 2.0 设备代码流（`XboxLive.signin offline_access`）
  - Xbox Live → XSTS → Minecraft Services 完整令牌链
  - 自动检查 Minecraft Java Edition 持有情况并读取玩家档案/皮肤
  - 访问令牌与刷新令牌使用 Windows DPAPI 加密后保存在本机
  - 支持离线账户（离线 UUID、本地皮肤头像）
- **游戏下载与安装**
  - Mojang 官方 `version_manifest_v2` 清单
  - 原版客户端、Libraries、Natives、Asset Index、资源文件、Log4j 配置
  - 并发下载、断点续传式跳过已完整文件、失败重试、可取消
  - 支持 BMCLAPI 镜像下载源
  - 支持 Fabric Loader 安装（自动补全基础原版）
  - 版本下载在右下角非模态任务卡中显示，可切换到其他页面，可取消
  - 只有客户端 JAR 就绪且未处于安装中的版本才进入启动列表
- **启动**
  - 解析版本继承链（Fabric profile → 原版）
  - 规则判断（Windows / x86_64）、参数占位符替换、旧版 `minecraftArguments`
  - Natives 解压、Classpath 构建、日志落盘
  - **启动前自动补全**：检查客户端 JAR、运行库、资源索引和全部资源对象，缺什么补什么
  - 正确合并现代版本的主库与 `natives-windows` 分类器（如 jtracy、LWJGL 3.3+），并解压新式原生库
  - 自动识别官方 Minecraft Launcher 的 `runtime/java-runtime-*`，不会重复下载已有 Java
  - 缺失或版本不足时可在右下角**非模态任务卡**中下载 Azul Zulu JRE，期间可继续操作启动器
- **原生 Win11 界面**
  - Mica 窗口背景、系统标题栏按钮、NavigationView 导航
  - **自动跟随 Windows 浅色/深色模式**，包括 Mica、标题栏按钮、卡片、对话框与文字
  - 首次启动由用户选择游戏目录
  - 原生 ContentDialog / InfoBar / Flyout / 文件选择器
  - Java 安装、版本下载、启动前补全与游戏启动使用右下角非模态进度卡，下载时仍可切换页面
  - 取消任务只显示中性的“已取消”，不会弹出安装失败错误
- **便携配置**
  - 优先把 `config.json`、日志、皮肤缓存与自动下载的 Java 放在程序目录的 `data/` 下
  - 程序目录不可写时回退到 `%LOCALAPPDATA%\MicLauncher`

![浅色模式](docs/light.png)

## 安装

从 [GitHub Releases](https://github.com/Stars-Twinkle/MicLauncher/releases) 下载最新版的 `MicLauncher-Setup-<版本>-x64.exe`（当前为 `1.0.14`）。

安装程序使用 Inno Setup 制作，安装到 `Program Files\MicLauncher`，启动安装时会请求管理员权限（UAC）。程序本身以普通用户运行，配置与日志写入 `%LOCALAPPDATA%\MicLauncher`。便携版 `MicLauncher-win-x64.zip` 仍然提供，解压即用。

## 系统要求

- Windows 10 1809+ / Windows 11，x64
- 构建需要 **.NET 8 SDK**
- 应用使用 `WindowsAppSDKSelfContained=true`，发布包无需预装 Windows App Runtime

## 构建

```powershell
dotnet restore
dotnet build MicLauncher.csproj -c Debug -p:Platform=x64
```

> 请显式指定 `MicLauncher.csproj`。仓库根目录同时存在 `MicLauncher.sln`，而解决方案只定义了
> `Debug|Any CPU` / `Release|Any CPU`（映射到项目的 x64）。直接写 `dotnet build -p:Platform=x64`
> 会优先选中解决方案并报 `MSB4126: 指定的解决方案配置"Debug|x64"无效`。

运行：

```powershell
dotnet run --project MicLauncher.csproj -p:Platform=x64
```

或直接用仓库脚本（已封装上面的构建坑；执行策略受限时用 `.cmd` 版本）：

```powershell
.\tools\build.ps1 -Run          # 构建并启动
tools\build.cmd -Run            # 同上，不受 PowerShell 执行策略限制
```

或直接启动：

```text
bin/x64/Debug/net8.0-windows10.0.19041.0/win-x64/MicLauncher.exe
```

只需要 .NET 8 SDK，不需要 Visual Studio 或单独安装 Windows SDK。更多开发细节见 [docs/dev](docs/dev/README.md)。

### CurseForge API Key（不进仓库）

仓库**不包含**任何 key。CurseForge 的 API Key 在构建时注入：

- 环境变量 `CURSEFORGE_API_KEY`，或
- 密钥目录（环境变量 `AIKey` 指向的目录，默认 `F:\Key`）下的 `CurseForge.txt`

`tools\build.ps1` / `tools\release.ps1` 会在构建前自动调用 `tools\gen-secrets.ps1`，把 key
按 `Base64(XOR 0xA7)` 写入 `Services/CurseForgeCredentials.Generated.cs`（已 `.gitignore`），
再编译进程序集。直接 `dotnet build` 也能编译，但会使用仓库里的空实现
（`CurseForgeCredentials.Generated.Default.cs`），CurseForge 相关功能不可用。

> 注意：编码只是避免明文出现在源码/二进制里，**不能防反编译** —— 发布版 exe 里的 key 仍可能被提取。

### 发布便携版

```powershell
powershell -ExecutionPolicy Bypass -File tools/release.ps1
```

脚本会生成干净的 `artifacts/MicLauncher-win-x64.zip`。发布流程使用独立暂存目录，并在打包前**强制删除 `data/`**；`MicLauncher.csproj` 也有发布前后双重删除与校验，确保 `data/config.json`（包含加密的 Microsoft 刷新令牌）不会进入发布包。

发布目录中的 `MicLauncher.exe` 可直接运行；首次运行才会生成 `Assets/` 旁的 `data/`。不要把运行后的 `data/` 再打包分发。

### 账户数据与发布安全

`data/config.json` 可能保存 DPAPI 加密后的 Microsoft 访问令牌、刷新令牌和账户信息。发布时：

- `MicLauncher.csproj` 在 publish 前后都会删除 `$(PublishDir)data`，并在发现 `data/config.json` 时中止发布；
- `tools/release.ps1` 使用独立目录、再次删除 `data/` 后打包；
- 不要手动把运行过的 `data/` 复制进发布包或源码仓库；
- 换机器或换 Windows 账户后，旧 DPAPI 令牌无法解密，需要重新登录。

## 目录结构

```text
MicLauncher/
├─ App.xaml / App.xaml.cs           WinUI 应用入口
├─ MainWindow.xaml                  Mica 主窗口、NavigationView、原生对话框
├─ Views/                           主页、下载、版本、账户、设置
├─ Services/
│  ├─ MicrosoftAuthService.cs       设备码登录 + Xbox/Minecraft 令牌链
│  ├─ VersionService.cs             Mojang 清单、下载补全、加载器与整合包
│  ├─ JavaService.cs                Java 扫描与 Azul Zulu 自动安装
│  ├─ LaunchService.cs              版本解析与 JVM 启动
│  ├─ AppState.cs                   配置、账户、版本、Java 状态
│  └─ ConfigService.cs              便携配置 / 日志 / 缓存路径
├─ Models/                          配置、账户、版本元数据模型
├─ Assets/                          图标、主页背景
├─ docs/dev/                        开发文档（构建、架构、问题清单）
└─ tools/
   ├─ build.ps1 / build.cmd         构建与运行
   ├─ release.ps1                   便携版发布
   └─ make_assets.py                生成原创界面素材
```

## 开发文档

- [01-构建与运行](docs/dev/01-环境与构建.md) — 构建命令、两个必踩的坑、目录结构、开发约定
- [02-架构与模块详解](docs/dev/02-架构与模块详解.md) — 分层、启动序列、服务机制、数据流、线程模型、不变量
- [03-问题清单与路线图](docs/dev/03-问题清单与路线图.md) — 缺陷清单（含 `文件:行号` 与修法）、扩展点、路线图

## 首次启动

![首次启动目录选择](docs/firstrun.png)

1. 选择 `.minecraft` 游戏目录（可选择已有目录或新建目录）。
2. 在“账户”页使用 Microsoft 正版登录，或创建一个离线账户。
3. 在“下载游戏”页选择版本安装；安装完成后回到主页启动。

## 配置 Microsoft 登录

当前构建默认使用本项目注册的 Azure 应用：

- 应用名称：`MicLauncher`
- 应用程序（客户端）ID：`280d0e29-78da-4b60-98c9-0e6dcd99fdf5`

因此 Microsoft 授权页会显示 **MicLauncher**。这个 ID 是公开标识，不是密码；设备代码流使用 `XboxLive.signin offline_access` 范围。

**如果登录时报 `AADSTS70002: client application must be marked as 'mobile'`**，说明该应用还没有开启设备代码流。请打开该应用 → **身份验证** → **允许公共客户端流** → **是** → 保存。之后即可正常登录。

如果要用自己的应用或公开分发，请替换客户端 ID：

1. 打开 [Microsoft Entra 应用注册](https://portal.azure.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade) 创建应用；
2. 名称填写 `MicLauncher`，账户类型选择“仅个人 Microsoft 账户”；
3. **身份验证** → **允许公共客户端流** → **是**；
4. 不需要客户端密码或重定向 URI；
5. 将“应用程序(客户端) ID”填入“设置 → Microsoft 登录”。

没有 Entra 目录时，Azure 会提示“创建应用程序的功能已被弃用”，需要先注册[免费 Azure 账户](https://azure.microsoft.com/free/)或加入 [Microsoft 365 开发人员计划](https://developer.microsoft.com/microsoft-365/dev-program)。

## PCL 参考

下载模块的分层思路参考了 [PCL 2.13.1.1](https://github.com/Meloong-Git/PCL/tree/2.13.1.1) 的版本元数据、资源补全、Java 与启动参数处理方式。PCL 2.99 版本已移除公开下载入口，因此没有按 2.99 的界面结构实现。本项目为独立 WinUI 3 实现，不包含 PCL 源码。

## 已知限制

- 加载器支持 Fabric、Quilt、Forge、NeoForge（Forge/NeoForge 走官方 installer）；整合包支持 Modrinth `.mrpack` 与 CurseForge 整合包，社区内容可浏览/下载 Mod、整合包、资源包、光影与数据包。
- 暂不支持 Prism Launcher / MultiMC 的 `mmc-pack.json` 整合包格式，也不自动安装 Mod 依赖。
- 资源下载主要按现代 Mojang Asset Index 设计；`pre-1.6` 的虚拟资源映射尚未完整实现，建议使用 1.7.10 及以上版本。
- 下载完整性目前只按文件大小校验，尚未比对 SHA-1。
- 正版登录需要账户拥有 Minecraft Java Edition；无法绕过所有权校验。
- 启动器不包含游戏本体，所有游戏文件均从 Mojang 官方或所选镜像下载。

## 验证状态

- 已实际安装 Minecraft 1.7.10 客户端与资源，并使用 Java 8 成功启动游戏进程。
- 已验证 26.3 版本清单加载、版本详情读取与 Fabric 版本列表。
- 自动 Java 下载使用 Azul Zulu JRE；部分网络下 CDN 可能较慢。

## License

MIT
