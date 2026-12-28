# Codex Quota Local

一个极简、纯本地优先的 Windows 顶部悬浮条，用**单个进程、单个托盘图标**同时跟随显示 **Codex** 与 **Google Antigravity** 的套餐剩余额度和重置时间，并可选显示 Codex public reset radar 预测。

它的设计目标不是功能堆砌，而是安全边界清楚、源码单文件容易审计、本地数据优先、零第三方运行时依赖。

## 功能

- **双端独立跟随（单进程守护）**：
  - Codex / ChatGPT 桌面窗口打开时，在其顶部标题栏吸附显示 Codex 剩余额度与重置时间。
  - Antigravity 桌面窗口打开时，在其顶部标题栏吸附显示 Antigravity 各模型共享池（如 `Gemini`、`Claude`）剩余百分比、重置倒计时与重置时间。
  - 两个软件分屏或双屏同时打开时，**两条顶部悬浮栏同时各自跟随对应窗口**；最小化时自动隐藏，切换其他全屏窗口时按原生窗口层级自然退居下层，且全程鼠标点击穿透（不影响拖拽标题栏和双击最大化）。
- **Codex 配额与扩展指标**：
  - 显示 5 小时窗口与 weekly 窗口剩余百分比和自然重置时间。
  - 默认先只读本地 `~/.codex/logs_2.sqlite`；若日志缺失、超过 60 秒或重置时间已过，再读取 `~/.codex/auth.json` 请求官方 usage endpoint。
  - 支持严格离线模式 `--offline-only`（不读 `auth.json`，不向互联网发请求）。
  - 可选显示 Codex `Credits` 余额（`--balance`）与多来源 24h reset radar（`--radar`）。
- **Antigravity 纯本地免登录配额**：
  - 自动读取本地 `~/.gemini/antigravity/daemon/hub_*.json` 中存活进程的端口与本地 CSRF token，仅通过本机回环地址 `127.0.0.1` 查询 `GetUserStatus`，无需额外登录账号，不向外部互联网发请求。
  - 自动将共享配额的模型聚合为简洁的模型池，并刻意忽略响应中的姓名、邮箱、头像等个人身份字段。
- **托盘单图标即时控制 & CLI 快照**：
  - 托盘右键菜单可单独开关 Codex / Antigravity 悬浮条、切换 Antigravity 倒计时显示、调节 Antigravity 标题栏水平避让偏移（`142 px / 210 px / 290 px`，默认避让右上角辅助面板按钮）、切换 Codex 数据源模式与刷新频率。
  - 附带 `CodexQuotaLocalCli.exe --snapshot` 命令行快照模式（支持 `--all` / `--antigravity`）。

示例显示：

```text
# Codex 顶部悬浮条
5h 56% -> 15:57  |  W 88% -> 9/15 12:22  |  Credits 769.65  |  Radar 24h 25%/67%/86%

# Antigravity 顶部悬浮条
Gemini 75.9% (4h46m -> 04:34)  |  Claude 100% (4h59m -> 04:48)
```

其中：

- `5h 56% -> 15:57` 表示 Codex 5 小时窗口剩余 56%，15:57 自然重置；`W 88% -> 9/15 12:22` 表示 weekly 窗口剩余 88%。
- `Gemini 75.9% (4h46m -> 04:34)` 表示 Antigravity 的 Gemini 共享配额池剩余 75.9%，距离重置还有 4 小时 46 分钟（04:34 重置）。
- `Credits` 表示账户可用附加点数余额（保留两位小数），不是周期额度百分比。
- `Radar 24h 25%/67%/86%` 表示公开 reset radar 来源（`oracle / signal / watch`）对未来 24 小时的预测/信号读数；某来源不可用时显示 `--`。

## 快速启动（双端同时跟随）

从 GitHub Release 下载最新的 portable zip 解压后，双击全功能双端跟随入口：

```text
Run-Follow-All.cmd
```

等价命令行：

```powershell
.\CodexQuotaLocal.exe --follow-all --radar --balance
```

如果只想默认开启其中一个目标，也可以使用：

```powershell
# 仅初始跟随 Codex（兼容旧版 Run-Follow-Codex.cmd）
.\CodexQuotaLocal.exe --follow-codex --radar --balance

# 仅初始跟随 Antigravity
.\CodexQuotaLocal.exe --follow-antigravity
```

说明：

- 无论以哪种参数启动，系统托盘始终**只显示一个图标**，且随时可以在托盘右键菜单中勾选/取消 `Follow Codex / ChatGPT` 与 `Follow Antigravity`。
- 对应桌面软件未运行时，后台自动暂停对该软件的轮询；软件启动后自动恢复吸附与刷新。
- 本工具不写开机启动项、不创建服务、不写注册表、不落盘任何配置或历史记录。如需开机自启，将 `Run-Follow-All.cmd` 的快捷方式放入 Windows 启动文件夹（`shell:startup`）即可。

## 托盘菜单

右键系统托盘图标可直接调整运行状态，无需重启：

- `Refresh now`：立即刷新所有已启用目标的额度与 radar。
- `Follow Codex / ChatGPT` & `Follow Antigravity`：独立开关两个软件的顶部悬浮条。
- `Antigravity countdown`：切换是否显示重置倒计时（如 `(4h46m -> 04:34)` vs `-> 04:34`）。
- `Antigravity titlebar offset`：切换标题栏右侧预留宽度（`142 px` / `210 px` 默认 / `290 px`），避免遮挡窗口右上角按钮。
- `Codex quota mode`：切换 `Auto: logs, then live`、`Offline only`、`Live first`。
- `Reset radar`：开关 Codex public reset radar。
- `Credit balance`：开关 credits 余额显示（严格离线模式下自动禁用 Codex 在线余额）。
- `Quota refresh` / `Radar refresh`：动态调整刷新间隔。

## 命令行快照（CLI）

```powershell
# 查看 Codex 快照（保持向后兼容）
.\CodexQuotaLocalCli.exe --snapshot
.\CodexQuotaLocalCli.exe --snapshot --balance --radar

# 同时查看 Codex + Antigravity 双端快照
.\CodexQuotaLocalCli.exe --snapshot --all --balance

# 仅查看 Antigravity 快照
.\CodexQuotaLocalCli.exe --snapshot --antigravity
```

所有 CLI 输出均已做隐私脱敏，不包含邮箱、姓名、Token、Account ID 或本地私有路径。

## 安全模型

- **Codex 默认（Auto）**：只读打开 `~/.codex/logs_2.sqlite`；仅当本地日志缺失、超过 60 秒或重置时间已过时，才在内存中读取 `~/.codex/auth.json` 请求 `https://chatgpt.com/backend-api/wham/usage`（禁用缓存与重定向）。
- **Codex 严格离线（`--offline-only`）**：只读 `~/.codex/logs_2.sqlite`，不读 `auth.json`，不发起任何外部互联网请求。
- **Antigravity 本地回环**：只读 `~/.gemini/antigravity/daemon/hub_*.json`，严格校验回环白名单 `127.0.0.1` 请求本机 `language_server` 的 `GetUserStatus`，绝不向外部互联网发送请求，且在解析阶段直接丢弃姓名、邮箱与头像字段。
- **Radar（`--radar`）**：仅向公开预测域名发起无凭据 GET 请求，不附带任何 token、account id 或本地日志。
- **零持久化**：不保存凭据、不保存历史、不写配置文件、不写注册表。

## 从源码构建与测试

使用 Windows 自带 `.NET Framework 4.x` 编译器构建，无需安装 Visual Studio、.NET SDK、Node.js 或 Python：

```powershell
.\test.ps1
.\build.ps1
```

构建产物：

- `CodexQuotaLocal.exe`：双端 GUI 悬浮条主程序。
- `CodexQuotaLocalCli.exe`：命令行快照工具。
- `Run-Follow-All.cmd`：Codex + Antigravity 双端跟随全功能入口。
- `Run-Follow-Codex.cmd`：仅初始跟随 Codex 的兼容入口。
- `dist/CodexQuotaLocal-v0.5.0-win-x64-portable.zip`：便携发布包。

`.\test.ps1` 运行全部 36 项合成回归测试（覆盖 Codex SQLite/在线新鲜度校验、余额精度、Antigravity 本地回环白名单、模型池聚合与进程存活过滤），测试全程不读取真实凭据且不联网。

## 环境变量

默认数据目录与测试覆盖变量：

- Codex：`CODEX_QUOTA_DATA_DIR` > `CODEX_HOME` > `%USERPROFILE%\.codex`
- Antigravity：`ANTIGRAVITY_QUOTA_DATA_DIR` > `%USERPROFILE%\.gemini\antigravity`

## 许可证

MIT
