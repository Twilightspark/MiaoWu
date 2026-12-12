# computer_* 工具参考

四个工具共享**一条会话确认**：一个会话第一次操作桌面时弹一次确认卡（允许本会话 / 拒绝）。
允许后本次会话后续的观察与动作全部放行，不再逐应用、逐次询问；
即使会话切到“完全权限”，也仍然要先过这一次确认。

## computer_state

参数：

| 字段 | 类型 | 默认 | 说明 |
|---|---|---|---|
| `window_id` | string | 空 | 省略时只列窗口；给出时观察该窗口 |
| `include_screenshot` | bool | true | 截一张图；返回缓存路径，并作为图片内容返回（模型支持图片时） |
| `include_tree` | bool | true | 读 UIA 元素树 |
| `max_elements` | int | 400 | 1–1000，超过会 `truncated` |
| `max_depth` | int | 10 | 1–15 |
| `include_menus` | bool | false | 菜单窗口（当前版本只标记，不展开） |
| `full_screen` | bool | false | 只在用户明确要求看整个屏幕时用；不带 window_id 也可用 |

返回文本的结构：

```text
桌面：未锁屏 · 普通桌面 · 会话 1
前台窗口：12345:…
窗口（3）：
- 12345:…  notepad.exe  "无标题 - 记事本"  [100,100 800x600]  前台

快照：s3 · 窗口 无标题 - 记事本 · [100,100 800x600]
截图：C:\Users\…\cache\computer-use\<会话>\20261210-101500-123.jpg（1280×720）
UIA：42 个节点：
[e1] Window "无标题 - 记事本" bounds=… enabled=1
  [e2] Edit "" bounds=… value="" actions=Value,Text
…
```

- `bounds` 是屏幕物理像素；副屏可以为负。
- 元素行里的 `actions=` 是当前快照探测到的 UIA 模式：`Invoke` / `Value` / `Toggle` /
  `Select` / `Expand` / `Scroll` / `Text` / `Range`。
- 密码框：`password=1 value=<redacted>`，并且禁止 `type` / `set_value`。

## computer_act

必填：`action`、`window_id`。

| action | 必填 | 可选 | 说明 |
|---|---|---|---|
| `click` | `element_id` 或 `x/y` | `button`、`click_count`、`hold_ms`、`coordinate`、`mode` | 元素有 Invoke 且是左键单击时优先走 Invoke |
| `move` | `element_id` 或 `x/y` | `coordinate`、`mode` | 只移动指针 / 悬停 |
| `scroll` | `element_id` 或 `x/y` | `delta_x`、`delta_y` | 正数向下 / 向右；一次一格 = 1 |
| `drag` | `from_x/from_y`、`to_x/to_y` | `button`、`mode` | v1 只支持坐标拖拽 |
| `type` | `text` | `element_id`、`mode` | 中文用 Unicode 直接送，不走 IME |
| `key` | `key` | `modifiers`、`element_id`、`mode` | 组合键建议分开写 modifiers |
| `invoke` | `element_id` | `action_name` | 只调用 UIA Invoke，不走坐标 |
| `set_value` | `element_id`、`value` | — | 替换输入框全文；只读 / 密码框会拒绝 |
| `wait` | — | `wait_ms` | 不碰桌面 |

坐标空间：

- `relative`（默认）：`x` 0–999 按窗口矩形换算。
- `screenshot`：最近一次截图的像素坐标；必须带 `snapshot_id`，窗口尺寸变了会 `cu_window_changed`。
- `screen`：物理屏幕坐标；只在用户明确要求时用，风险更高。

键名表：

- 字母 `a`–`z`、数字 `0`–`9`、`f1`–`f24`。
- `enter`、`tab`、`esc`、`space`、`backspace`、`delete`、`insert`、`home`、`end`、
  `pageup`、`pagedown`、`up`、`down`、`left`、`right`。
- 组合用 `modifiers: ["ctrl"]` + `key: "s"`；不要写 `"ctrl+s"` 单字符串（兼容解析，但 schema 以分开为准）。
- **禁止**：`ctrl+alt+del`、`win+l`（不可注入，直接拒绝）。
- **谨慎**：`alt+f4`、`ctrl+w`、带 `win` 的组合。会话已确认时不会逐次弹审批，但这类动作会关掉窗口，先确认用户真的要求。

返回：

```text
动作已投递：click（background）· 窗口标题已变化
提示：dispatched 不代表界面已完成；下一步请重新 computer_state 验证。
```

`titleChanged=false` 时不要立刻断言失败：有些应用改的是内部状态而不是标题。再观察一次界面 / UIA 再决定。

## computer_app

| action | 必填 | 说明 |
|---|---|---|
| `launch` | `app` | exe 绝对路径，或开始菜单里能解析的名字；不接受参数 |
| `activate` | `window_id` | 只切前台；最小化会先恢复 |

`launch` 会等主窗口最多 8 秒；没等到会返回 `window_id=null` 并提示再 `computer_state` 列一次。
终端、UAC、MiaoWu 自身与默认黑名单应用会被拒绝。

## computer_end

结束本次电脑操作：清空快照、释放 helper。已经发出的输入不能撤销；结束之后旧 `window_id`
仍然可以重新观察（id 本身不变），但旧 `element_id` 一定失效。

## 错误码

| 错误码 | 含义 | 下一步 |
|---|---|---|
| `cu_disabled` | 全局开关未开 | 请用户到 设置 → 电脑操作 打开（`settings_set` 会被拒绝） |
| `cu_no_consent` | 本会话还没有确认 | 请用户在会话确认卡上允许，或不再重试 |
| `cu_paused` | 用户接管后暂停 | 等用户点「继续」，然后重新观察 |
| `cu_window_gone` | 窗口关闭 / id 失效 | 重新列窗口 |
| `cu_stale_snapshot` | 快照过期 | 重新观察 |
| `cu_stale_element` | 元素 id 过期 | 重新读树 |
| `cu_screenshot_required` | 坐标动作没有截图 | 先截图 |
| `cu_window_changed` | 窗口尺寸变了 | 重新截图 |
| `cu_secure_desktop` | 安全桌面（UAC / 登录） | 停止，请用户处理 |
| `cu_session_locked` | 锁屏 | 请用户解锁 |
| `cu_uipi_blocked` | 目标完整性更高 | 停止，说明需要管理员 |
| `cu_background_ignored` | 后台消息可能被忽略 | 建议前台（需批准）或换元素动作 |
| `cu_foreground_denied` | 前台切换失败 / 未允许 | 请用户点一下窗口或改设置 |
| `cu_unsupported` | 游戏 / DRM / 无 Invoke | 说明限制 |
| `cu_capture_denied` | 截图黑屏 / 被遮挡 | 先激活再截图 |
| `cu_image_unsupported` | 模型不支持图片 | 只用 UIA 文本 |
| `cu_busy` | 别的会话在操作 | 等或 `computer_end` |
| `cu_helper_missing` | 没找到 helper | 请用户重装 / 重启应用 |
| `cu_helper_lost` | helper 崩溃 | 重新观察，不要重放 |
| `cu_timeout` | 超时 | 重新观察 |
| `cu_cancelled` | 用户停止 | 停止 |
| `cu_password_blocked` | 密码框 | 请用户自己输入 |
| `cu_blocked_app` | 黑名单应用 | 改用 pwsh 或让用户手动操作 |
| `cu_invalid_action` / `cu_invalid_arguments` | 参数问题 | 修正后重试一次 |
