# 常见任务怎么做

所有示例都省略了 `window_id` / `element_id` 的具体值：它们必须来自当次 `computer_state`，
不能沿用上一轮的数字。

## 1. 记事本：写字并保存到桌面

```text
computer_app(action=launch, app=notepad.exe)
computer_state                    → 找到 notepad.exe 的窗口
computer_state(window_id=…, max_depth=6)
computer_act(action=type, window_id=…, text="第一行\n第二行")
computer_act(action=key, window_id=…, key="ctrl+s")
computer_state                    → 出现“另存为”对话框（新窗口）
computer_state(window_id=对话框)
computer_act(action=set_value, window_id=…, element_id="e…", value="C:\\Users\\你\\Desktop\\笔记.txt")
computer_act(action=invoke, window_id=…, element_id="e…")   // 保存按钮
computer_state(window_id=记事本)
```

- 中文直接送 Unicode，不需要切换输入法。
- 保存对话框是新窗口：重新列窗口，不要拿记事本的 `window_id` 去填对话框。
- 覆盖已有文件会弹“是否替换”：重新观察，点“是”之前先确认用户要覆盖。

## 2. 资源管理器：打开目录、选中文件

```text
computer_state
computer_app(action=launch, app=explorer.exe)
computer_act(action=key, window_id=…, key="ctrl+l")
computer_act(action=type, window_id=…, text="D:\\报告")
computer_act(action=key, window_id=…, key="enter")
computer_state(window_id=…, max_depth=12)
```

地址栏用 `Ctrl+L` 比在树里一层层点更稳。进入目录后，文件项通常是 `ListItem`，
可以用 `invoke` 打开，或 `click` 选中后再按 `enter`。

删除文件对话框：先确认用户确实要删；`Delete` 键与右键菜单都可能弹确认框。

## 3. 表单 / 设置：优先 set_value

```text
computer_state(window_id=…, max_depth=14)
computer_act(action=set_value, window_id=…, element_id="e12", value="张三")
computer_act(action=invoke, window_id=…, element_id="e18")
computer_state(window_id=…)    → 看是否出现校验错误
```

- `set_value` 会替换输入框全文；要追加文字时先 `click` 输入框，再用 `type`。
- 下拉框：`expand` 不是独立 action，直接 `invoke` 或 `click` 展开，再 `click` 选项。
- 复选框：`click` 元素；不确定状态时先看 UIA 行的 `actions` 与 `value`。

## 4. 浏览器

坐标点网页风险最高（提示注入 + 页面变动）。优先：

1. 用 `web_search` / `web_fetch` 拿结构化内容；
2. 必须操作已登录页面时，用 `computer_state` 读 UIA 树，按元素名找按钮 / 链接；
3. Chrome / Edge 对后台消息经常不响应：如果 `titleChanged=false` 且界面没变，
   不要连续重试；请用户允许前台模式，或让用户自己点。

不要在网页里输入密码、支付信息或验证码。

## 5. Office / WPS

- 已有 `office-wps` 技能时，**优先用 `wps_bridge.exe` 读写文档**，不要靠点击 Ribbon。
- 只有必须看界面 / 操作未保存的对话框时才用 computer use。
- WPS / Office 的 Ribbon 是自绘控件，UIA 可能稀疏；这种情况下截图 + 坐标点击更可靠，
  但坐标必须在当次截图上量。

## 6. 菜单与对话框

- 菜单点击后往往会新建一个弹出窗口；`computer_state` 重新列窗口，找标题为空但类名是
  `#32768` 的菜单窗口（当前版本会列出普通顶层窗口，菜单项可能读不到）。
- 读不到菜单项时：用键盘（`alt` 打开菜单 → 方向键 → `enter`）比坐标更稳。
- 对话框按钮名通常是“确定 / 取消 / 是 / 否 / 保存”；先读 UIA 再点，不要盲点回车。

## 7. 等待与重试

- 界面动画 / 网络加载后，先 `computer_act(action=wait, wait_ms=500)` 或直接重新观察。
- 同一个动作最多重试一次；第二次仍无变化就停下来问用户，不要连续点。
- 窗口标题不变不代表失败：以 UIA / 截图里的实际控件状态为准。
