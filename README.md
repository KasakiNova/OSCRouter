# OSC 路由器（OSCRouter）

一个 Windows 桌面 OSC/UDP 路由工具：把多个软件发来的 OSC 消息按独立端口接入，统一转发给 VRChat 或其他 OSC 接收程序，也可以按路径复制给额外工具。界面支持查看实时路径、最新值、收包次数和来源状态。

## 下载

- 直接下载：[`OscRouter.exe`（最新 Release）](https://github.com/KasakiNova/OSCRouter/releases/latest/download/OscRouter.exe)
- 发布页面：[GitHub Releases](https://github.com/KasakiNova/OSCRouter/releases/latest)
- 获取源码：

```powershell
git clone https://github.com/KasakiNova/OSCRouter.git
cd OSCRouter
```

Release 中的 exe 为 Windows x64 自包含发布，通常无需另外安装 .NET。当前 `main` 分支已迁移到 WinUI 3；如果 Release 版本较旧，可按下面的步骤编译最新代码。

## 使用

### 快速开始：多个软件接入 VRChat

1. 在 VRChat 动作菜单中打开 **OSC → Enabled**。
2. 启动 `OscRouter.exe`。程序默认监听本机 UDP `9100`，并转发到 `127.0.0.1:9000`（VRChat 默认接收端口）。
3. 在发送软件中关闭 OSCQuery 自动发现，手动把 UDP 目标设为 `127.0.0.1:9100`。
4. 如果有第二个软件，在 OSCRouter 左侧点击**添加**，新增端口 `9101`，再把第二个软件的 UDP 目标设为 `127.0.0.1:9101`。
5. 保持各入口的**转发到 OSC 目标**为勾选。发送消息后，在**实时路径**中查看路径、最新值和计数，底部的**收包**、**OSC 主路已发**计数应增加。

| 发送软件 | 软件中的目标地址 | 路由器转发目标 |
| --- | --- | --- |
| 软件 A | `127.0.0.1:9100` | `127.0.0.1:9000` |
| 软件 B | `127.0.0.1:9101` | `127.0.0.1:9000` |

### 常用操作

- **复制给其他程序**：让接收程序先监听一个 UDP 端口（例如 `9200`）；在**实时路径**中选中路径，点击**复制所选路径**，目标填 `127.0.0.1:9200`。匹配支持精确、前缀和通配符；`*` 不跨 `/`，`**` 可以跨 `/`。
- **处理来源冲突**：如果多个入口控制同一路径，选中要保留的入口和路径，点击**信任当前入口**。信任按完整路径全局生效，其他入口的该路径会被主路和所有复制规则拦截。
- **接收 VRChat 输出**：VRChat 默认从 UDP `9001` 输出。需要时手动添加 `9001` 入口；该入口默认仅复制，请配置明确的复制目标，不要直接转回 `9000` 形成回路。
- **局域网设备接入**：选中入口后点击**切换范围**，可从“仅本机”切到监听所有 IPv4 网卡。请只在可信网络中开启，并用防火墙限制访问来源。
- **配置文件**：默认保存在 `%LOCALAPPDATA%\OscRouter\router.json`。如需便携使用，退出程序后把 `router.json` 放到 `OscRouter.exe` 同目录即可。

## 编译

编译当前 `main` 分支需要：

- Windows 10 版本 2004 或更高版本，x64；
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)；
- Windows SDK `10.0.26100` 或包含对应 Build Tools 的 Visual Studio 环境。

```powershell
# 直接运行
dotnet run --project OscRouter.csproj

# 发布为 Windows x64 自包含单文件
dotnet publish OscRouter.csproj -c Release -p:PublishProfile=SingleFile
```

发布产物位于 `dist/single/OscRouter.exe`。

可选：运行检查。

```powershell
dotnet test Checks/Checks.csproj -c Release
```

## 赞助

如果 OSCRouter 对你有帮助，欢迎通过 [爱发电 · KasakiNova](https://afdian.com/a/KasakiNova) 支持作者继续开发和维护。

## 许可证

本项目使用 [Apache License 2.0](LICENCE)。
