# MicLauncher

一个 Windows 上的 Minecraft Java 版启动器 —— 下载游戏、管理版本与整合包、装模组、一键启动，界面是 Windows 11 原生的 Fluent 风格。

![主页](docs/home.png)

## 下载

- **官网**：<https://www.miclauncher.cn>
- **GitHub Releases**：<https://github.com/Stars-Twinkle/MicLauncher/releases>

每版提供两个文件：

| 文件 | 说明 |
|---|---|
| `MicLauncher-Setup-<版本>-x64.exe` | 安装版（推荐），安装到 `Program Files\MicLauncher`，创建开始菜单快捷方式 |
| `MicLauncher-win-x64.zip` | 便携版，解压即用 |

## 能做什么

- **正版 / 离线登录** —— Microsoft 正版设备码登录，也支持离线账户与自定义皮肤
- **下载游戏** —— 原版、Fabric、Quilt、Forge、NeoForge；自动补齐缺失文件，支持 BMCLAPI 镜像与断点续传
- **整合包** —— 导入 Modrinth `.mrpack` / CurseForge 整合包；社区内容（Mod、整合包、资源包、光影、数据包）可浏览下载
- **版本管理** —— 多版本并存、版本隔离、打开版本目录 / 模组目录
- **服务器** —— 「版本管理」下面的独立页：推荐服务器列表从官网在线拉取（`/api/servers.php`，当前含 Gorabbit开放共享服务器 8 条线路）+ 自己添加的服务器；原生 Expander 折叠线路列表，启动前对多条线路做 Server List Ping 检测、自动选最优线路，一键进入（1.20+ `--quickPlayMultiplayer`，1.6.1–1.19 `--server/--port`）；服务器报告的是版本区间（如 `Velocity 1.7.2-26.2` → 1.7.2 ~ 26.2 的正式版都支持）：已安装版本在区间内就直接进，没命中弹 ComboBox 让用户选区间里要补的原版并自动下载；主页展示「最近游玩的服务器」与上次连接通道
- **模组与资源** —— 按版本管理 Mod / 资源包 / 光影 / 数据包，Mod 依赖提示；改错可回退
- **任务列表** —— 下载、安装、启动都是任务，进度可见、可取消、失败可「继续」
- **MicLauncher 账号** —— 「账户 › MicLauncher 账户」子页：登录弹窗（邮箱 + 密码，直连 auth 服务，不打开浏览器）；登录后页内直接改**昵称**、**头像**、退出登录（与官网账号中心共享同一个 `/api/profile.php`）；可**绑定 Microsoft 账号**（设备码 OAuth，只绑定微软账号名称/邮箱，不关联游戏；徽标 + 状态点列表项，点开看详情与解除绑定）
- **更新通道** —— 官网（miclauncher.cn）/ GitHub 官方 / 镜像加速
- **原生体验** —— Mica 背景、跟随系统深 / 浅色、原生对话框

## 安装

1. 打开官网或 GitHub Releases，下载 `MicLauncher-Setup-<版本>-x64.exe`
2. 运行安装程序（会请求管理员权限）
3. 首次启动选择 `.minecraft` 游戏目录

便携版：解压 `MicLauncher-win-x64.zip` 到任意目录，双击 `MicLauncher.exe`。

配置与日志在 `%LOCALAPPDATA%\MicLauncher`（便携运行时优先放在程序目录旁的 `data/`）。

## 系统要求

- Windows 10 1809+ / Windows 11，x64
- 不需要单独安装 .NET 或 Windows App Runtime（已自带）

## 首次启动

![首次启动](docs/firstrun.png)

1. 选择 `.minecraft` 游戏目录（可以用已有的，也可以新建）
2. 到「账户」页登录 Microsoft 正版，或创建离线账户
3. 到「下载游戏」页选择版本安装，回到主页点「启动游戏」

## 常见问题

**游戏里看不到自己的正版皮肤？**
检查是否开着 Steam 加速 / 代理 / 抓包类工具（例如 Steamcommunity302）。它们会把 Mojang 域名劫持到本地并用自签证书替换 HTTPS，游戏的 Java 不信任该证书，就拉不到皮肤。关掉它或把 Minecraft 相关域名排除后重启游戏即可。

**下载很慢 / 更新检查失败？**
设置 → 更新 → 更新源：默认是「官网」，也可以选「GitHub 官方」或「镜像加速」；下载游戏的源可以选 BMCLAPI。

更新通道：`设置 → 更新 → 更新通道` 可选 `Latest · 正式版` 或 `Public Beta · 预发布`。官网源下 Latest 读 `/api/latest.php`、Public Beta 读 `/api/latest.php?channel=beta`；GitHub / 镜像源下分别读正式版（releases/latest）与预发布版（GitHub Releases，含 Pre-release）。官网下载页同样可在 Latest / Public Beta 之间切换。

**登录时报 AADSTS70002？**
见 [docs/dev/04-开发与发布.md](docs/dev/04-开发与发布.md) 的「配置 Microsoft 登录」。

**换电脑后要重新登录？**
登录令牌用 Windows DPAPI 加密保存在本机，换机器或换 Windows 账户后需要重新登录。

## 更新通道

设置 → 更新 → 更新源：

- **官网**（默认）—— 国内直连更稳；检测失败会自动回退 GitHub
- **GitHub 官方**
- **镜像加速**

选「官网」时，下载安装包会依次尝试 官网 → GitHub → GitHub 加速，全部失败才报错。

## 开发 / 构建

构建、发布、密钥注入、架构与问题清单都在 [docs/dev](docs/dev/README.md)。

## License

[MIT + No Capture License (MITNC-1.1)](LICENSE)（源码可用许可 source-available，非 OSI 开源）。
