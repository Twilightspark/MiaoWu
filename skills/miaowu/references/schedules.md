# 定时任务

定时任务 = 一条 RRULE 规则 + 一段到点投递的 prompt。到点后宿主把它当作**用户消息**
投进目标会话，模型照常运行工具（受当前权限档位与审批约束）。

不要手改 `%USERPROFILE%\.miaowu\schedules.json`：任务页、工具与内存状态共用一份，
外部写入会在下一次 Tick 被覆盖，也不会有投递记录。

---

## 1. 规则格式

`rrule` 是两行文本：`DTSTART` 一行 + `RRULE` 一行。

```text
DTSTART;TZID=Asia/Shanghai:20261207T090000
RRULE:FREQ=WEEKLY;BYDAY=MO
```

- `DTSTART` 支持 `DTSTART:<时间>` 与 `DTSTART;TZID=<时区>:<时间>` 两种写法；
  时间格式：`yyyyMMdd'T'HHmmss`、`yyyyMMdd'T'HHmm`、`yyyy-MM-dd'T'HH:mm:ss`、
  `yyyy-MM-dd'T'HH:mm`，末尾加 `Z` 表示 UTC。
- `TZID` 按该时区解释墙上时间：常用 IANA 名（`Asia/Shanghai`、`Asia/Tokyo`、
  `Europe/London` 等）和 Windows 时区名（`China Standard Time`）都可以；省略时按本机时区。
  要固定 UTC 就在时间末尾写 `Z`。
- 第二行必须是 `RRULE:` 开头；不认识的行直接 `invalid_rrule`。

### 1.1 支持的字段

| 字段 | 取值 | 说明 |
|---|---|---|
| `FREQ` | `DAILY` / `WEEKLY` / `MONTHLY` | 必填；**不支持** `YEARLY`、`HOURLY`、`MINUTELY`、`SECONDLY` |
| `INTERVAL` | 1–365 | 每 N 天 / 周 / 月，默认 1 |
| `BYDAY` | `MO,TU,WE,TH,FR,SA,SU` | **只能用于 WEEKLY**；不写取 DTSTART 的星期 |
| `BYHOUR` | 0–23，逗号列多个 | 覆盖 DTSTART 的小时；与 `BYMINUTE` 取笛卡尔积 |
| `BYMINUTE` | 0–59，逗号列多个 | 覆盖 DTSTART 的分钟；与 `BYHOUR` 取笛卡尔积 |
| `BYTIME` | `HH:mm`，逗号列多个 | MiaoWu 扩展：精确时刻列表；**不能**与 `BYHOUR` / `BYMINUTE` 同用 |
| `COUNT` | 1–1000 | 总发生次数；从 DTSTART 起数 |
| `UNTIL` | ICS 时间 | 结束时刻；不能早于 DTSTART |

`BYHOUR` / `BYMINUTE` 写多个值时，同一个周期里会按笛卡尔积产生多个发生时刻
（例如 `BYHOUR=9,10;BYMINUTE=0,30` 一天 4 次）。注意 `DTSTART` 只决定从哪一刻起算：
第一个周期里早于 DTSTART 的时刻会被跳过，**之后的周期包含网格的全部时刻**
（所以 09:30 起算的 `BYHOUR=9;BYMINUTE=0,30` 在第二天仍会有 09:00）。

要精确控制时刻集合（比如只跑 09:30、10:00……14:30，不要 09:00），用 `BYTIME`。
一天里的多个时点都用**一条任务**表达，不要按时刻拆成多条。

其余字段（`BYMONTH`、`BYMONTHDAY`、`BYSETPOS`、`WKST`、`BYSECOND`）一律报
`不支持的 RRULE 字段`。

### 1.2 一次性提醒

`FREQ=YEARLY` 会被拒绝，并提示改用：

```text
DTSTART;TZID=Asia/Shanghai:20261207T090000
RRULE:FREQ=DAILY;COUNT=1
```

把 `DTSTART` 设成目标时间，就是「到点提醒一次」。

### 1.3 常用写法

| 需求 | 规则 |
|---|---|
| 每天 09:00 | `DTSTART:20261203T090000` + `RRULE:FREQ=DAILY` |
| 每个工作日 08:30 | `DTSTART:20261203T083000` + `RRULE:FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR` |
| 每周一 09:00 | `DTSTART:20261207T090000` + `RRULE:FREQ=WEEKLY;BYDAY=MO` |
| 每两周周五 17:00 | `DTSTART:20261204T170000` + `RRULE:FREQ=WEEKLY;INTERVAL=2;BYDAY=FR` |
| 每月 1 日 10:00 | `DTSTART:20261201T100000` + `RRULE:FREQ=MONTHLY` |
| 每周日晚 20:00，共 12 次 | `DTSTART:20261206T200000` + `RRULE:FREQ=WEEKLY;BYDAY=SU;COUNT=12` |
| 每天 18:00 到年底 | `DTSTART:20261203T180000` + `RRULE:FREQ=DAILY;UNTIL=20261231T180000` |

月规则遇短月按当月最后一天夹取（1 月 31 日 → 2 月 28/29 日），不跳过。

### 1.4 一天多个时刻（一条任务）

工作日 09:30–14:30 每半小时（9 次，午休 12 点不跑；精确避开 09:00）：

```text
DTSTART;TZID=Asia/Shanghai:20261207T093000
RRULE:FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR;BYTIME=09:30,10:00,10:30,11:00,11:30,13:00,13:30,14:00,14:30
```

`BYTIME` 就是这 9 个时刻，没有多余发生；如果写成
`BYHOUR=9,10,11,13,14;BYMINUTE=0,30`，第二天会多出 09:00。**不要为每个时刻各建一条任务。**

---

## 2. 投递目标（`target`）

| 值 | 含义 | 适用 |
|---|---|---|
| `this_session` | 投递到创建它的会话（默认） | 用户就在这个会话里盯着 |
| `new_once` | 首次投递新建一个会话，之后**复用**这一个 | 无人值守的周期维护（推荐） |
| `new` | 每次投递都新开一个会话 | 每次都要独立上下文、不怕会话多 |

`new_once` 的会话 id 记在任务上，删任务不会删会话。
应用关闭期间不补跑；下次到点照常。到点只投递一次，然后重算下一次。

---

## 3. 工具

### `schedule_create`

| 参数 | 必填 | 说明 |
|---|---|---|
| `title` | 是 | ≤ 200 字符 |
| `prompt` | 是 | ≤ 8000 字符；到点原样作为用户消息 |
| `rrule` | 是 | 见上 |
| `target` | 否 | 默认 `this_session` |

### `schedule_edit`

`id` 必填，其余按需：`title` / `prompt` / `rrule` / `active`。
改规则会重算下次触发；`active=false` 停用、`true` 恢复。

### `schedule_list` / `schedule_view`

- `schedule_list`：`all`（bool，默认 false）→ 只列启用 / 列全部。
- `schedule_view`：`id` → 完整规则原文、下次触发、投递次数、上次摘要。

任务页与工具看到的是同一份数据：用户可以在页面上暂停、立即执行、删除。

---

## 4. 执行模型与推理等级

- 任务可以带自己的执行模型与推理等级（任务页里设置），投递时覆盖该条输入的默认值。
- 不带时用全局默认模型（`agent.defaultModelId`）与默认推理档。
- 模型不可用（没有 Key / 接口失败）→ 任务记录失败，系统通知，下次到点重试。

---

## 5. 审批与无人值守

| 任务内容 | 默认权限 | 完全权限 |
|---|---|---|
| 只读（检索、读取、体检） | 直接跑 | 直接跑 |
| 只写工作区报告（`write`） | 停在审批 | 直接跑 |
| 写知识页（`ingest` / `compile` / `write`） | 停在第一次写 | 直接跑 |

所以：

- 体检、摘要这类「只读 + 只写报告」的任务可以真正无人值守。
- 整理 / 编译类任务在默认权限下会停在审批，需要用户在场点「允许」。
  要无人值守就得把该任务切到完全权限，同时把 prompt 的范围写死（只处理哪些 raw、
  最多几页、不许删除）——权限越大，prompt 越要收窄。
- 审批超时 / 被拒：任务记录失败，不重试同一步；不要用同一个 prompt 原样连发。

---

## 6. prompt 怎么写

好 prompt 的四件事：

1. **先加载手册**：「先加载 miaowu 技能，读 references/knowledge.md」。
2. **限定范围**：处理哪几份 raw / 哪类页面 / 哪个时间窗。
3. **限定动作**：只出报告不改页 / 最多写 1 页 / 不许删除。
4. **失败怎么办**：拿不到就写「未完成」并说明原因，不要重试同一调用。

示例（知识体检，每周一 09:00）：

```text
先加载 miaowu 技能，读 references/knowledge.md 第 9 节。
调用 knowledge_lint（scope=all）拿确定性结果；再按语义清单检查「矛盾 / 过时 / 缺页 / 缺链接」。
把结果写到 wiki/lint-<今天的日期>.md，按 error / warning / info 分组，每条给出页面 id 与一句处理建议。
不要修改任何页面，不要调用 knowledge_write。报告为空就写「本周没有发现问题」。
```

示例（周报，每周五 17:00）：

```text
先加载 miaowu 技能，读 references/recipes.md 的「周报」一节。
用 knowledge_list 找本周更新过的页面，knowledge_read 精读其中 3–5 页，
按 templates/weekly-report 的结构生成周报，write 到工作区 reports/<今天>-weekly.md。
不要归档到知识库；写完把路径告诉我。
```

---

## 7. 配方速查

| 任务 | 频率 | 要点 | 详见 |
|---|---|---|---|
| 知识体检 | 每周一 09:00 | `knowledge_lint` + 语义清单，只写报告 | recipes |
| 知识摘要 | 每周日 20:00 | 汇总本周新增 / 更新页，写 `syntheses/weekly-<date>.md` | recipes |
| 周报 | 每周五 17:00 | 按模板生成到工作区 `reports/` | recipes |
| 收件箱整理 | 每日 18:00 | 未编译 raw → 每次最多 3 份 | recipes |

---

## 8. 排障

| 现象 | 原因 | 处理 |
|---|---|---|
| `invalid_rrule` | 格式 / 字段不支持 | 按 §1 重写；不要用 YEARLY |
| `schedule_not_found` | id 不存在或已删 | `schedule_list` 拿真实 id |
| `schedule_conflict` | 任务在任务页被改过 | `schedule_view` 重读再改 |
| 到点没跑 | 应用没运行 / 任务已停用 / 规则已结束 | 看任务页状态与 `active` |
| 跑了但没写页 | 停在审批 | 看会话里的审批卡；或收窄 prompt 改只读 |
| 每次一个新会话 | `target=new` | 改成 `new_once` |
