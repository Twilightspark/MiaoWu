# 设置参考（config.json）

配置只有一个入口：`%USERPROFILE%\.miaowu\config.json`（随 `MIAOWU_DATA_DIR` 变化）。
模型改配置**只能**走 `settings_get` / `settings_set`；设置页写的是同一份文件、同一份内存对象。

为什么不能手改：

1. 应用内存里有一份 `AppSettings`，下一次保存会覆盖外部写入。
2. 外部写入不会触发「立即生效」（审批策略、自动更新、知识开关都按内存读取）。
3. 手写 JSON 没有范围校验、没有备份、没有审计，写坏了应用下次启动只能回落默认值。

---

## 1. 结构

```json
{
  "schemaVersion": 1,
  "firstLaunch": false,
  "ui": {
    "windowWidth": 1440,
    "pet": { "enabled": false, "scale": 1.0 }
  },
  "agent": {
    "autoUpdate": true,
    "approvalPolicy": "ask",
    "context": { "autoCompactEnabled": true },
    "knowledge": { "enabled": true }
  }
}
```

- 未知字段会被保留（写回时不丢），但 `settings_*` 只认白名单里的键。
- `schemaVersion` 与 `firstLaunch` 是应用内部字段；`secrets*` 是密钥数据（实际存在
  `secrets.dat`，DPAPI 加密）。它们一律 `settings_denied`。

---

## 2. 可改键（`settings_set` 白名单）

本表的键全部 `restartRequired = false`：改完立即生效（应用每次使用前重读）。

### 2.1 通用 / 智能体

| JSON 键 | 类型 | 默认 | 范围 / 取值 | 设置页位置 |
|---|---|---|---|---|
| `agent.autoUpdate` | bool | `true` | true / false | 通用 → 基础（自动更新） |
| `agent.approvalPolicy` | enum | `ask` | `ask` / `never` | 通用 → 智能体（流程审批） |
| `agent.goalAutoContinue` | bool | `true` | true / false | 通用 → 智能体（任务目标） |
| `agent.exploreExpanded` | bool | `true` | true / false | 通用 → 智能体（探索展开） |
| `agent.skillsEnabled` | bool | `true` | true / false | 暂无入口 |
| `agent.autoTitle` | bool | `true` | true / false | 暂无入口 |
| `agent.contextFilesEnabled` | bool | `true` | true / false | 暂无入口 |
| `agent.maxParallelTools` | int | `8` | 1–16 | 暂无入口 |
| `agent.temperature` | number | `0.7` | 0–2 | 暂无入口 |
| `agent.historyLimit` | int | `200` | 10–5000 | 暂无入口 |
| `ui.language` | enum | `zh` | `zh` / `en`（英文开发中） | 通用 → 基础（系统语言） |

说明：

- `agent.approvalPolicy`：`ask` 每个需要审批的动作都询问；`never` 从不询问（自动放行）。
  风险拦截（`Blocked`）不受它影响。这是全局默认，会话里还能临时切权限档位。
- `agent.maxParallelTools`：一步内并行工具池的并发数；需要审批的调用不进池（独占成屏障）。
- `agent.temperature`：采样温度；只影响之后的新请求，不重写已落盘的会话。
- `agent.historyLimit`：一次请求最多带多少条历史消息（更早的靠压缩摘要承接）。
- `agent.autoTitle`：首轮结束时用模型改写会话标题；关掉后标题停在首条消息截断。
- `agent.skillsEnabled`：技能目录与 `skill` 工具的总开关。
- `agent.contextFilesEnabled`：是否把工作区约定文件（如 `AGENTS.md`）纳入上下文。

### 2.2 上下文管理

| JSON 键 | 类型 | 默认 | 范围 | 设置页位置 |
|---|---|---|---|---|
| `agent.context.autoCompactEnabled` | bool | `true` | true / false | 暂无入口 |
| `agent.context.autoCompactPercent` | int | `55` | 20–95 | 暂无入口 |
| `agent.context.timeContextEnabled` | bool | `true` | true / false | 暂无入口 |
| `agent.context.reminderEnabled` | bool | `true` | true / false | 暂无入口 |

- `autoCompactPercent`：占用到这个百分比时，在步骤边界自动深压；模型主动
  `request_compaction` 不受它限制。
- `timeContextEnabled`：是否在请求尾部临时注入当前时间 / 时区（不落盘、不进消息流）。
- `reminderEnabled`：是否在 40% 占用时注入一次提醒。

### 2.3 个人知识

| JSON 键 | 类型 | 默认 | 范围 | 设置页位置 |
|---|---|---|---|---|
| `agent.knowledge.enabled` | bool | `true` | true / false | 无界面入口（`settings_set`） |
| `agent.knowledge.archiveAnswers` | bool | `true` | true / false | 通用 → 知识库（回答归档） |
| `agent.knowledge.archiveAnswers` | bool | `true` | true / false | 通用 → 知识库（回答归档） |
| `agent.knowledge.maxPages` | int | `5000` | 100–100000 | 无界面入口（`settings_set`） |
| `agent.knowledge.root` | string | 空 | **只读** | 通用 → 知识库 → 知识位置 |

- `enabled=false`：知识页入口隐藏、知识工具返回 `knowledge_unavailable`；**文件保留**。
  改回 `true` 立刻恢复（应用每次调用重读）。
- `archiveAnswers`：问答里是否显示「存为查询页」。
- `maxPages`：页数上限；到顶后导入与编译仍拒绝新建页面。
- `root`：空表示默认 `%USERPROFILE%\.miaowu\knowledge`。**`settings_set` 永远拒绝**
  （`settings_denied`），因为迁移涉及暂停编译、复制、校验、整体改名与回滚，必须走设置页。

### 2.4 宠物

| JSON 键 | 类型 | 默认 | 范围 | 设置页位置 |
|---|---|---|---|---|
| `ui.pet.enabled` | bool | `false` | true / false | 宠物（显示宠物） |
| `ui.pet.scale` | number | `1` | 0.25–3（见下） | 宠物（宠物大小） |

- `ui.pet.scale` 是显示倍率，1.0 ≈ 200 px 高。工具接受 0.25–3，但设置页与运行时把有效值
  夹在 0.6–1.6；传给工具的值越界不会报错，会被夹取。给用户报「像素」时按
  `scale × 200` 说，例如 `1.0` → `200 px`。

### 2.5 电脑操作

| JSON 键 | 类型 | 默认 | 范围 | 设置页位置 |
|---|---|---|---|---|
| `agent.computerUse.enabled` | bool | `false` | true / false | 电脑操作（自动操作）**只读** |
| `agent.computerUse.inputMode` | enum | `background` | background / allow-foreground | 电脑操作（输入模式：后台操作 / 前台操作） |
| `agent.computerUse.screenshotLongEdge` | int | `1280` | 480–2000 | 电脑操作（截图质量） |
| `agent.computerUse.retentionHours` | int | `24` | 0–168 | 电脑操作（截图保留） |
| `agent.computerUse.includeScreenshotByDefault` | bool | `true` | true / false | 电脑操作 |
| `agent.computerUse.maxActionsPerTurn` | int | `20` | 0–200 | 无界面入口（`settings_set`） |

- `enabled` **不能由 `settings_set` 打开**（`settings_denied`）。唯一激活入口是
  设置 → 代理 → 电脑操作：打开时释放用户级 `computer-use` 技能并注入 4 个工具，关闭时撤销。
  这个技能不在能力市场展示。
- `inputMode=background` 只投递后台合成消息；`allow-foreground` 允许模型显式请求前台
  真实键鼠（仍受会话确认约束）。`ask-foreground` 是旧配置值，按前台操作处理，设置页不再提供。
- 应用级持久授权在 `%USERPROFILE%\.miaowu\computer-use\apps.json`，按进程名聚合；
  设置页「已允许的应用」可以撤销，撤销只影响后续调用。
- 全局停止快捷键 `agent.computerUse.stopHotkey` 默认 `Ctrl+Alt+Shift+Q`，与胶囊「停止」、
  托盘「停止电脑操作」等价。

---

## 3. 存在但不经工具暴露的键

下面这些键在 `config.json` 里真实存在，但**不在白名单**，`settings_set` 会返回
`settings_unknown_key`。需要改时说明「这项目前只能改配置文件 / 在界面上操作」，
不要尝试绕过。

| 段 | 键 | 说明 |
|---|---|---|
| 根 | `schemaVersion` | 配置结构版本；内置字段 |
| 根 | `firstLaunch` | 首次引导标记；内置字段 |
| `agent` | `systemPrompt` | 自定义系统提示前缀 |
| `agent` | `defaultProviderId` / `defaultModelId` | 默认模型（模型菜单写入） |
| `agent` | `reasoningEffort` | 推理等级（模型菜单写入） |
| `agent` | `maxOutputTokens` | 单次输出上限；默认由上下文窗口推导 |
| `agent` | `maxConcurrentRequests` / `maxHotSessions` | 并发请求与热会话数 |
| `agent` | `closeAction` | 关闭窗口行为（通用 → 基础 → 系统关闭） |
| `agent` | `requestTimeoutSeconds` / `idleTimeoutSeconds` | 网络与空闲超时 |
| `agent` | `toolsEnabled` / `maxToolCallsPerTurn` | 工具开关与单步调用上限 |
| `agent` | `maxToolCallsPerTurn` | 单步最多几个工具调用 |
| `agent` | `showLogOnError` | 出错时是否提示看日志 |
| `agent` | `onboardingCompleted` | 与 `firstLaunch` 同源 |
| `agent` | `proxyMode` / `proxyUrl` | 代理设置 |
| `agent` | `startMinimized` / `checkUpdatesOnStartup` | 启动行为 |
| `agent` | `updateUrl` / `mirrorUrl` | 更新源与国内镜像 |
| `agent` | `toolOutput` | 工具输出预算（行数 / 字节 / 溢出落盘） |
| `agent` | `versions` | 工作区版本历史（自动保存、保留策略） |
| `agent.context` | `reminderPercent` / `timeContextIntervalMinutes` | 提醒线与时间注入间隔 |
| `agent.context` | `recentBudgetTokens` / `summaryTokenLimit` | 压缩预算 |
| `agent.knowledge` | `historyVersions` | 每页保留历史版本数 |
| `agent.knowledge` | `excludes` | 导入时跳过的敏感文件模式 |
| `agent` | `skillPaths` | 额外技能目录 |
| `ui` | `window*` / `theme` / `language` / `active*` / `tabs` | 窗口与会话状态 |
| `ui.pet` | `gravity`（0–1）/ `restitution`（0–1）/ `sleepMinutes` / `topmost` / `hasPosition` / `left` / `top` / `packsEnabled` / `packs` | 宠物行为与位置 |

---

## 4. `updatedAt` 与冲突

`settings_get` 返回的 `updatedAt` 是 `config.json` 的最后写入时间，格式
`yyyy-MM-ddTHH:mm:sszzz`（UTC 偏移 +00:00）；文件不存在时为空串。

正确姿势：

```text
1) settings_get  {"key": "agent.maxParallelTools"}
2) settings_set  {"key": "agent.maxParallelTools", "value": 4,
                  "expectedUpdatedAt": "2026-12-03T02:10:00+00:00"}
```

- 传了 `expectedUpdatedAt` 且与当前文件时间不一致 → `settings_conflict`，**一个字节都没写**。
  处理：重新 `settings_get` 拿新值和时间，再决定要不要按新值改。
- 不传 → 不做冲突校验。只在「没有别的会话、用户就在旁边」时省略。
- 比较按秒粒度、按时间点比较，所以 `+08:00` 与 `+00:00` 的等价写法不会误判。

---

## 5. 写入时发生什么

1. 白名单与类型 / 范围 / 枚举校验（先在临时对象上跑，失败时真实对象不变）。
2. 冲突校验（见上）。
3. 把 `config.json` 备份到 `backups\config\<yyyyMMdd-HHmmssfff>.json`。
   备份失败 → `settings_io_error`，**不写**（宁可失败也不做无备份的写入）。
4. 通过 App 注入的保存回调原子写 `config.json`（同目录临时文件 + `File.Replace`）。
5. 记日志 `settings.set`：`键：旧值 → 新值`（不含密钥）。
6. 返回旧值、新值、是否需重启、新的 `updatedAt`。

工具不记录 `value` 到审计，只记 `key=...`；所以**不要**把密钥类内容塞进任何设置值。

---

## 6. 回答用户时的口径

- 改成功：「已把 `agent.autoUpdate` 从 `true` 改成 `false`，立即生效。」（带旧值与新值）
- 需要重启：本表没有这种键；如果返回 `restartRequired=true`，就说「需要重启 MiaoWu 后生效」。
- 被拒：说清是哪类拒绝（只读 / 内部字段 / 密钥 / 未知键 / 冲突），并给下一步。
- `agent.knowledge.root` 被拒时固定引导：
  「知识位置涉及迁移，请在 设置 → 通用 → 知识库 → 知识位置 里更改。」

## 7. 常见配置组合

| 目的 | 改什么 |
|---|---|
| 关掉自动更新 | `agent.autoUpdate=false` |
| 不再弹审批（谨慎） | `agent.approvalPolicy=never`（风险拦截仍生效） |
| 让目标自动续跑 | `agent.goalAutoContinue=true` |
| 关闭技能系统 | `agent.skillsEnabled=false`（`skill` 工具会看不到任何技能） |
| 关闭个人知识 | `agent.knowledge.enabled=false`（页面隐藏、工具不可用，文件保留） |
| 提高并行度 | `agent.maxParallelTools=16`（上限 16） |
| 让上下文更早压缩 | `agent.context.autoCompactPercent=45`（范围 20–95） |
| 关闭桌宠 | `ui.pet.enabled=false` |
| 切换系统语言（子智能体通知语言随之） | `ui.language=en` |
