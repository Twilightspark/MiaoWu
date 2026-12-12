# 电脑操作排障

## 先看三件事

1. `settings_get agent.computerUse`：`enabled` 是否为 true，`inputMode` 是什么。
2. `computer_end` 后重新 `computer_state`：helper 卡死时重新调用会重启它。
3. 日志目录 `%USERPROFILE%\.miaowu\logs\` 里的 `app-*.log`：搜 `computer-use`。

## 症状 → 处理

### `cu_disabled`

全局开关没开。先问用户，让用户到 **设置 → 代理 → 电脑操作 → 自动操作** 打开。
`settings_set agent.computerUse.enabled` 会被拒绝（唯一激活入口是设置页）；
不要改配置文件绕过，也不要自己反复调用。

### `cu_paused`

用户接管了桌面（动了键鼠）。不要继续动作；等用户点顶部胶囊的「继续」，然后重新
`computer_state`。继续后旧快照与旧坐标都不保证有效。

### `cu_helper_missing`
应用目录里没有 `MiaoWu.ComputerUse.Helper.exe`。让用户重装或把 helper 放回应用目录；
开发环境可以用环境变量 `MIAOWU_COMPUTER_USE_HELPER` 指到 helper 的绝对路径。

### `cu_helper_lost` / `cu_timeout`

UIA provider 卡死时主进程会杀掉 helper。之后第一次调用会自动重启。
重新观察当前界面，**不要重放**已经发出的输入。连续两次超时就停止，让用户手动处理。

### `cu_secure_desktop` / `cu_session_locked`

UAC 弹窗、登录界面、锁屏。不要尝试注入或关掉 UAC。请用户手动完成后再回来。

### `cu_uipi_blocked`

目标窗口以更高权限运行（管理员）。降低目标权限、用非提权实例，或让用户手动操作。
当前版本不提供提权 helper。

### `cu_blocked_app`

终端 / UAC / MiaoWu 自身 / 默认黑名单。改用 `pwsh` 工具执行命令，
或让用户手动操作。

### `cu_capture_denied` 或截图全黑

- 目标窗口被别的窗口挡住，且 `PrintWindow` 不可用。
- 先 `computer_app(action=activate, window_id=…)` 把它切到前台，再 `computer_state`。
- 有些 DWM / 自绘窗口 `PrintWindow` 永远黑屏；只能读 UIA 或用前台截图。

### UIA 树很空 / `uia_unavailable`

- Chrome / Electron / Java / Qt 的 UIA 可能稀疏，换坐标 + 截图。
- 老 MFC / IE 可能只有 MSAA；当前版本没有 MSAA 兜底，读不到就按视觉处理。
- 提高 `max_depth`（≤15）或降低 `max_elements` 重新读；先读根节点再逐层展开。

### 后台点击没反应（`cu_background_ignored`）

`PostMessage` 对以下目标经常无效：游戏、raw input、部分 Electron / Chrome、全局热键。
处理顺序：

1. 改 UIA 元素动作（`invoke` / `set_value`）；
2. 请用户把设置 → 代理 → 电脑操作 → 输入模式改成「前台操作」（`agent.computerUse.inputMode=allow-foreground`），再用 `mode=foreground`；
3. 仍然无效就说明该应用不支持自动化，停止。

不要连续重试同一个后台点击。

### 中文输入变成问号 / 乱码

`type` 用 Unicode 直接送，绕过 IME；如果目标只认键盘布局，改用 `set_value`。
不要为了输入中文去切换系统输入法。

### 高 DPI / 多显示器坐标偏移

- helper 已声明 `dpiAware=true`，坐标是物理像素。
- 截图坐标 → 屏幕坐标：`sx = captureLeft + px * captureWidth / imageWidth`。
- 相对坐标 → 屏幕坐标：`sx = windowLeft + round(x / 1000 * windowWidth)`。
- 副屏可能在主屏左侧 / 上方，允许负坐标；不要假设原点在 (0,0)。

### 视觉模型看不到截图

模型声明 `SupportsImages=false` 时，工具仍会返回截图路径，但请求里不会带图片。
只用 UIA 文本推进；需要用户看图时，把路径给用户。

## 诊断命令（开发 / 支持）

```powershell
# 直接跑 helper 的环境体检（不经过 MiaoWu）
& "$env:ProgramFiles\MiaoWu\MiaoWu.ComputerUse.Helper.exe" --doctor

# 看当前配置
Get-Content "$env:USERPROFILE\.miaowu\config.json" -Raw
```

`--doctor` 返回协议版本、系统架构、DPI、会话号、屏幕矩形、桌面名与窗口数量。
