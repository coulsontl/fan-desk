# FanDesk

FanDesk 是一款面向 Windows 的轻量硬件监控与风扇控制工具：原生 C# 后端负责采集传感器、控制风扇并提供本地 HTTP API，网页控制面板通过 Microsoft Edge 的 App 模式打开，程序常驻系统托盘。所有数据都留在本机，不依赖任何云服务。

## 功能特性

- **硬件监控**：CPU、GPU、主板、内存、硬盘的温度与负载，包括 CPU 封装温度、GPU 核心温度、GPU 显存占用率与已用 / 总显存，以及主板传感器。
- **磁盘容量概览**：在硬件概览的每块本机硬盘名称下直接显示可用 / 总容量；远端 Linux 设备按物理盘聚合展示，无 SMART 的设备保留挂载点容量列表。
- **风扇控制**：通过 LibreHardwareMonitorLib 控制主板风扇与 NVIDIA 显卡风扇，支持软件调速、停转与交还 BIOS / 驱动默认控制。
- **预设模式**：BIOS 默认、静音模式、均衡模式、强冷散热，以及可保存的「我的预设」。
- **硬件告警**：高温、CPU 风扇停转、机箱风扇噪音区间与分区剩余空间不足等。
- **高温 Fail-Safe**：危险温度连续出现 3 次时，自动恢复全部 BIOS 默认控制。
- **启动与睡眠恢复**：重启电脑后首次启动恢复 BIOS 默认（不清除已保存的「我的预设」）；同一次开机周期内退出后重新启动服务，以及系统睡眠 / 休眠唤醒后，自动记住并恢复之前的模式或手动风扇转速（若睡前已触发高温 Fail-Safe，唤醒后仍保持 BIOS 默认）。
- **退出恢复**：退出程序、注销或关机前恢复所有风扇默认控制。
- **托盘常驻**：单击托盘图标打开面板，右键菜单可在 BIOS 默认、静音、均衡、强冷散热与「我的预设」之间切换，或退出；使用 `--no-tray` 可作为纯后台服务运行，避免与其他宿主托盘图标重复。
- **Edge App 面板**：使用 Edge 独立配置目录的 App 窗口显示界面，不占用浏览器标签页。
- **本地 HTTP API**：仅监听回环地址，供面板与外部脚本查询状态、切换模式。
- **AI Toolbox 顶栏集成**：附带原生扩展插件，可把完整面板嵌入 AI Toolbox 顶栏 Tab，并在其系统托盘菜单中切换模式。
- **远端只读监控**（可选）：通过本机 OpenSSH 免密采集 Linux / OpenWrt 设备的负载、内存、温度与磁盘信息，不修改远端任何配置。

## 运行要求

| 项目 | 要求 |
|---|---|
| 操作系统 | Windows 10 / 11 x64 |
| 运行时 | .NET Framework 4.7.2 或更高（Windows 11 自带 4.8） |
| 传感器驱动 | PawnIO（LibreHardwareMonitor 访问主板传感器所需） |
| 浏览器 | Microsoft Edge（App 窗口；缺失时回退默认浏览器） |
| 权限 | 管理员（清单已声明 requireAdministrator） |
| 远程监控 | 可选，需要 OpenSSH 客户端与免密公钥登录 |

硬件传感器与风扇控制依赖 LibreHardwareMonitorLib 0.9.6。程序会在状态中返回驱动检测结果，未安装 PawnIO 时面板会给出提示。

## 一键构建

本机无需安装 .NET SDK，`build.ps1` 使用系统自带的 `csc.exe`（C# 5 语法）编译：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

脚本按以下三档顺序准备依赖：

1. **指定解压目录**：传入 `-LhmDir` 时，从该目录复制运行时 DLL 到 `lib\`（排除 OxyPlot、Aga.Controls、Microsoft.Win32.TaskScheduler 等 UI 程序集），大小相同的文件跳过。
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\build.ps1 -LhmDir .\LibreHardwareMonitor
   ```
2. **本地离线**：未传入 `-LhmDir`，但 `lib\LibreHardwareMonitorLib.dll` 已存在时，直接使用 `lib\` 中的依赖构建。
3. **自动下载**：两者都没有时，从 GitHub Release 下载 LibreHardwareMonitor 0.9.6 压缩包，解压到临时目录并复制所需 DLL，结束后清理临时目录。下载失败时可用前两种方式手动准备。

其他说明：

- 编译前会检查 `src\FanDesk.cs`、清单、运行时配置、`csc.exe` 与图标文件；缺少图标时提示先运行图标脚本。
- 构建参数为 `/target:winexe /platform:x64 /optimize+ /langversion:5 /win32manifest:... /win32icon:...`。
- 成功时应为 0 错误、`编译警告: 0`，并以退出码 0 结束；失败时返回非 0 退出码。
- 若 `FanDesk.exe` 正在运行，脚本会拒绝编译，请先从托盘退出。

图标资产（`assets\icon-256.png`、`web\icon.png`、`FanDesk.ico`）由母版图生成。默认读取 `assets\icon-master.png`，也可用 `--source` 指定其他图片：

```powershell
python .\scripts\make_icon.py
python .\scripts\make_icon.py --source .\assets\icon-master.png
```

## 配置

首次运行前，把示例配置复制为本地配置：

```powershell
Copy-Item .\config.example.json .\config.json
```

`config.json` 属于个人配置，已加入 `.gitignore`，不会被提交。JSON 不支持注释，字段含义以下文为准。

### 顶层字段

| 字段 | 说明 |
|---|---|
| `theme` | 面板主题，`light` 或 `dark` |
| `localHostName` | 本机在面板设备切换栏中的显示名称 |
| `lastMode` | 上次使用的模式记录（`default` / `silent` / `balanced` / `cooling` / `custom` / `manual`），用于同次开机内重开服务或睡眠唤醒后自动恢复；重启电脑后首次启动会复位为 `default` |
| `manualTargets` | 手动风扇转速记录（控制 ID 到 0–100 百分比），用于同次开机内重开服务或睡眠唤醒后自动恢复手动调节 |
| `custom` | 「我的预设」保存的风扇百分比 |
| `fanProfiles` | 风扇通道档案，按控制 ID 索引 |
| `presets` | 预设模式定义 |
| `remoteHosts` | 远端设备白名单；缺失或为空时不启用远端监控 |

### fanProfiles

每个键是控制 ID（例如主板或显卡的风扇通道），值为包含九个字段的对象：

| 字段 | 类型 | 说明 |
|---|---|---|
| `label` | 字符串 | 面板显示名称 |
| `role` | 字符串 | 通道角色：`cpu`、`case`、`gpu`、`pump` |
| `canStop` | 布尔 | 是否允许停转 |
| `minPercent` | 整数 | 软件调速下限 |
| `maxPercent` | 整数 | 软件调速上限 |
| `noiseThreshold` | 整数或 null | 噪音提醒阈值（百分比），null 表示关闭 |
| `hint` | 字符串 | 面板上的通道说明 |
| `order` | 整数 | 面板排序，越小越靠前 |
| `known` | 布尔 | 是否为已确认通道；未确认通道按防误停策略处理 |

安全兜底优先于配置：`role` 为 `cpu` 的通道禁止停转，实际下限不低于 25%；`role` 为 `pump` 的通道禁止停转，实际下限不低于 30%。即使配置中写了更小的值，也会被提升到安全下限。

### presets

`presets` 下可配置 `silent`、`balanced`、`cooling` 三个键，每项包含：

| 字段 | 说明 |
|---|---|
| `label` | 面板与托盘显示名称 |
| `desc` | 面板描述文字 |
| `targets` | 控制 ID 到目标百分比的映射 |

未配置 `presets` 时使用通用策略：静音模式将可停机箱风扇设为 40%；均衡模式设为 55%；强冷散热将机箱风扇设为 80%、CPU 风扇 80%、GPU 风扇 70%。CPU 与水泵仍受安全下限与禁停保护。

### remoteHosts

远端设备通过本机 `ssh.exe` 免密只读采集，需要预先配置 OpenSSH 公钥登录。每个条目包含五个字段：

| 字段 | 说明 |
|---|---|
| `id` | 设备标识，用于 `/api/remote?id=...` |
| `name` | 面板显示名称 |
| `host` | 主机名或 IP，例如 `192.0.2.10` |
| `user` | 登录用户 |
| `desc` | 设备描述 |

`id`、`host`、`user` 仅允许 `[A-Za-z0-9._-]`，非法条目在加载时丢弃，防止命令注入。`remoteHosts` 默认留空即不启用远端监控。

## 面板与 API

程序启动后把 HTTP 端口与随机 Token 写入程序目录的 `runtime.port`，同时写入用户级发现文件 `~/.fandesk/runtime.port`（启动时自动创建该目录），格式均为 `端口:token`。面板地址为 `http://127.0.0.1:<端口>/`，默认端口为 `48271`，被占用时自动递增。

托盘菜单包含：打开面板、BIOS 默认、静音模式、均衡模式、强冷散热、我的预设（保存后可用）、恢复默认并退出。

### 命令行参数

| 参数 | 说明 |
|---|---|
| `--silent` | 启动后不自动弹出面板，仅常驻后台并提供本地 API。 |
| `--no-tray` | 不创建系统托盘图标，适合作为纯后台服务运行（例如由 AI Toolbox 插件提供界面）。 |

两个参数相互独立，可以组合使用：

```powershell
FanDesk.exe --silent --no-tray
```

该组合启动后不弹窗口、不创建托盘图标，但仍会正常提供 `runtime.port` 与本地安全 HTTP API；退出或系统注销 / 关机前仍会恢复 BIOS 默认风扇控制。需要再次打开面板时，重新运行一次 `FanDesk.exe` 即可通知已有实例打开面板。

本地 API 仅监听 `127.0.0.1`：

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/status` | 返回完整状态快照（硬件、风扇、告警、预设、远端设备） |
| GET | `/api/remote?id=server` | 返回指定远端设备的只读监控数据 |
| POST | `/api/mode` | `{"mode":"default\|silent\|balanced\|cooling\|custom"}` |
| POST | `/api/fan` | `{"controlId":"...","action":"set\|stop\|default","percent":50}` |
| POST | `/api/preset/save` | 把当前软件控制值保存为「我的预设」 |
| POST | `/api/autostart` | `{"enabled":true,"noTray":false}` 开启或关闭免 UAC 开机自启；`noTray` 缺省为 `false` |
| POST | `/api/theme` | `{"theme":"light"}` 或 `{"theme":"dark"}` |
| POST | `/api/show` | 打开面板 |
| POST | `/api/exit` | 恢复默认并退出程序 |

POST 请求必须携带 `X-FanDesk-Token: <token>`；需要 JSON 请求体的接口（`/api/mode`、`/api/fan`、`/api/theme`、`/api/autostart`、`/api/preset/save`）还必须声明 `Content-Type: application/json`。Token 每次启动随机生成。

## 安全机制

- **本地 API 防护**：仅绑定 `127.0.0.1`；校验 `Host` 与 `Origin` 白名单；每次启动生成随机 Token；POST 请求校验 `X-FanDesk-Token` 与 JSON 内容类型。
- **防护边界**：本地随机 Token 与 `Host` / `Origin` 校验用于防止浏览器跨站请求与 CSRF，不构成同机同用户恶意进程的权限隔离边界。开启「免 UAC 开机自启」会以最高权限运行当前 `FanDesk.exe`，请将程序放在可信目录。
- **风扇安全下限**：CPU 风扇禁止停转且最低 25%；水泵禁止停转且最低 30%；`canStop=false` 的通道同样拒绝停转。
- **未识别通道保护**：未在 `fanProfiles` 中声明的通道按防误停策略处理，默认不可停转、最低 25%。
- **高温 Fail-Safe**：非 BIOS 默认且非强冷散热模式下，连续 3 次采样超过危险阈值时，恢复全部 BIOS 默认控制并记录原因。
- **睡眠 / 恢复**：从睡眠 / 休眠唤醒 2 秒后重建硬件对象并先恢复 BIOS 默认，再自动恢复之前的模式或手动风扇设置；若唤醒前已触发高温 Fail-Safe，唤醒后仍保持 BIOS 默认。
- **启动恢复**：通过 Windows 内核易失注册表标记区分「重启电脑」与「同次开机内重开服务」——重启后首次启动恢复 BIOS 默认（不清除已保存的「我的预设」，仅把 `lastMode` 复位为 `default`）；同一次开机周期内退出再启动会自动恢复之前的模式或手动风扇设置。注销 / 关机（含快速启动）时清理该易失标记，普通退出服务、睡眠、休眠不清理。
- **退出恢复**：托盘退出、系统注销与关机前恢复所有风扇默认，并删除程序目录与 `~/.fandesk` 下的 `runtime.port`。
- **远端只读**：只执行读取 `/proc`、`/sys`、`smartctl`、`df` 等只读命令；设备必须在白名单内；每台设备缓存 4.5 秒，单次 SSH 采集超时 8 秒。

## 目录结构

```text
FanDesk\
├─ FanDesk.exe                 # 编译产物
├─ FanDesk.exe.config          # 运行时配置
├─ FanDesk.exe.manifest        # 管理员权限与 DPI 声明
├─ FanDesk.ico                 # 程序图标
├─ config.example.json         # 配置模板（已脱敏）
├─ config.json                 # 本地配置（不提交）
├─ runtime.port                # 运行态端口与 Token（不提交）
├─ aitoolbox-plugin\           # AI Toolbox 顶栏扩展插件
│  ├─ package.json
│  └─ tab\
│     ├─ index.html
│     ├─ icon.png
│     └─ tab-icon.png
├─ build.ps1                   # 依赖准备与编译
├─ LICENSE
├─ README.md
├─ lib\                        # LibreHardwareMonitor 运行时 DLL
├─ src\FanDesk.cs              # 原生后端源码
├─ assets\icon-256.png         # 图标预览
├─ scripts\
│  ├─ make_icon.py             # 生成 PNG / 多尺寸 ICO
│  ├─ Toggle-AutoStart.ps1     # 开机自启切换
│  └─ Create-Shortcut.ps1      # 创建桌面快捷方式
├─ 切换开机自启.cmd            # 双击切换开机自启
└─ web\
   ├─ index.html               # 控制面板
   └─ icon.png                 # 网页图标
```

## 开机自启与快捷方式

开机自启使用 Windows 计划任务 `FanDeskAutoStart`，在用户登录时以最高权限运行 `FanDesk.exe --silent`，不弹出 UAC。

```powershell
# 查看状态（只读，无需管理员）
powershell -ExecutionPolicy Bypass -File .\scripts\Toggle-AutoStart.ps1 -Status
# 开启（需要管理员）
powershell -ExecutionPolicy Bypass -File .\scripts\Toggle-AutoStart.ps1 -Enable
# 开启且不创建托盘图标（适合作为 AI Toolbox 插件的后台服务）
powershell -ExecutionPolicy Bypass -File .\scripts\Toggle-AutoStart.ps1 -Enable -NoTray
# 关闭（需要管理员）
powershell -ExecutionPolicy Bypass -File .\scripts\Toggle-AutoStart.ps1 -Disable
```

`-NoTray` 为可选开关：开启时计划任务实际启动参数为 `--silent --no-tray`，否则保持 `--silent`；脚本会回显实际启动参数。也可以双击 `切换开机自启.cmd` 交互式切换（默认使用 `--silent`）。

面板顶部操作栏也支持免 UAC 一键开启 / 关闭开机自启：桌面版默认写入 `--silent`（保留托盘），AI Toolbox 插件版默认写入 `--silent --no-tray`（无托盘后台）。该操作通过 `/api/autostart` 直接创建或删除 `FanDeskAutoStart` 计划任务，无需再打开 PowerShell 脚本。

创建桌面快捷方式：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Create-Shortcut.ps1
```

计划任务与快捷方式保存绝对路径，移动项目目录后需重新创建。

## 作为 AI Toolbox 顶栏插件使用

`aitoolbox-plugin\` 是一个 AI Toolbox 原生扩展插件（`kind: extension`）：它在 AI Toolbox 主顶部栏注册 FanDesk Tab，并在 AI Toolbox 的系统托盘菜单中提供风扇模式切换。插件页面复用 `web\index.html` 的完整面板，只把文件与网络访问改为 AI Toolbox Bridge。

安装（在项目根目录执行）：

```powershell
aitoolbox plugin install ./aitoolbox-plugin
aitoolbox plugin reload fandesk-monitor
```

安装后主顶栏出现 FanDesk Tab。`FanDesk.exe` 启动时会自动把端口与令牌写入用户级发现文件 `~/.fandesk/runtime.port`，插件在 `package.json` 中通过 `aiToolbox.fsRoots` 声明了对 `~/.fandesk` 的只读需求，因此首次打开时页面顶部会显示紧凑的连接提示条：点击「一键授权连接」即可由 AI Toolbox 记录授权并自动连接；也可以在 AI Toolbox 插件中心的「目录权限」中批准该项。若 `~/.fandesk` 尚未创建，请先启动一次 `FanDesk.exe`。顶部栏的文件夹按钮保留，可随时手动选择 FanDesk 安装目录。

插件同时声明了 `process:spawn` 权限。在支持该能力的 AI Toolbox 版本中，若后台服务未运行，面板横幅会直接提供「启动服务」。`FanDesk.exe` 每次启动都会把自身完整路径写入 `~/.fandesk/install.path`（退出时保留）。插件启动服务时按以下顺序查找路径：优先复用插件「配置选项」中的 `executablePath`；没有时读取 `~/.fandesk/install.path`（需已授权 `~/.fandesk`）；两者都不存在才需要首次手动选择一次 `FanDesk.exe`。读取到的路径会自动保存到「配置选项」的 `executablePath` 字段，之后无论是「启动服务」还是退出后的「重新启动服务」，都会直接复用已记住的路径，不再弹出选择框；也可以随时在插件中心打开 FanDesk 的「配置选项」手动修改 `executablePath`。首次启动仍需在 AI Toolbox 的启动确认弹窗与 Windows UAC 中允许，插件以 `FanDesk.exe --silent --no-tray` 拉起后台服务并自动等待连接；不支持 `aiToolbox.process` 的旧版宿主则保持「重新检测 / 手动选目录」流程。

已开启免 UAC 开机自启时，插件会优先通过计划任务启动后台服务：`FanDesk.exe` 把自启状态写入 `~/.fandesk/autostart.state`（退出时保留），插件读取到开启状态后调用 `Start-ScheduledTask -TaskName FanDeskAutoStart`，无需再次确认 UAC；若计划任务触发失败（例如宿主权限不足或任务已被删除），或触发后等待超时仍未连上服务，则自动回退为直接启动 `FanDesk.exe`；未开启开机自启时同样直接启动 `FanDesk.exe`。

原生托盘菜单与 AI Toolbox 托盘菜单均支持 BIOS 默认、静音、均衡、强冷散热与「我的预设」五种模式切换；「我的预设」在保存过自定义转速前保持禁用。

推荐配合免 UAC 开机自启，让插件随时有后台服务可用：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Toggle-AutoStart.ps1 -Enable -NoTray
```

该计划任务以 `FanDesk.exe --silent --no-tray` 启动：不弹窗口、不创建托盘图标，FanDesk 的顶栏 Tab 与 AI Toolbox 托盘菜单成为唯一入口。插件面板顶部的「开机自启」按钮同样以 `--silent --no-tray` 一键开启或关闭该项计划任务。

插件只通过 `aiToolbox.net.fetch` 访问 `127.0.0.1` 上的 FanDesk API，并且只读取已授权目录中的 `runtime.port`（优先使用 `~/.fandesk` 发现文件）。若 FanDesk 重启导致 Token 变化，插件会重读 `runtime.port` 并自动重试一次；页面切到后台时会暂停本机与远端轮询，切回前台立即刷新。

## 常见问题

- **温度或转速为空、风扇不可控**：确认已安装 PawnIO 并以管理员身份运行。
- **面板打不开**：确认 `web\index.html` 存在；Edge 未安装时会回退默认浏览器。
- **端口冲突**：程序会在默认端口之后自动寻找空闲端口，以 `runtime.port` 中的实际值为准。
- **构建时下载依赖失败**：手动下载 LibreHardwareMonitor 0.9.6 发布包并解压，使用 `-LhmDir` 指定目录，或把 DLL 放入 `lib\`。
- **远端设备无数据**：检查 OpenSSH 是否可用、公钥是否已写入远端 `~/.ssh/authorized_keys`，并确认 `remoteHosts` 条目合法。

## 许可证

本项目以 MIT 许可证发布，Copyright (c) 2026 coulsontl，详见 `LICENSE`。

第三方组件：LibreHardwareMonitorLib 以 MPL-2.0 许可证分发；PawnIO 按其自身许可证分发。使用与再分发时请遵守对应许可证条款。
