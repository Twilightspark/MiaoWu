# 配方

每个配方都是「用户说什么 → 你按什么顺序调什么 → 怎么验收」。
所有配方都遵守同一组前提：先加载 `miaowu` 技能、先读后写、写操作等审批、失败不原样重试。

---

## 1. 周报（从模板生成）

**触发**：「帮我写这周的周报」「按周报模板生成周报」。

**前置**：知识库启用；`wiki\templates\` 里有周报模板（没有就先 `knowledge_list(type=template)`
确认，模板由宿主内置并在首次使用时复制出来）。

**步骤**：

1. `knowledge_list` `{"type": "template"}` — 找周报模板的 id。
2. `knowledge_read` `{"id": "kn_template_weekly-report"}` — 读结构、`variables`、写作要求。
3. 收集素材（按优先级）：
   - `knowledge_list` 里 `updated` 落在本周的页面；
   - 用户指定的工作区文件 / 会话内容；
   - 用户口述的要点。
4. `knowledge_read` 精读 3–5 页（不要贪多；每页按 `maxBytes` 截断）。
5. 在会话里起草，按模板结构填：本周概览 / 完成事项 / 进行中 / 风险与需要支持 / 下周计划。
   每项写「做了什么、结果、影响」；风险写「影响 + 需要谁支持」；下周计划 ≤ 5 项。
6. `write` 到工作区 `reports\<yyyy-MM-dd>-weekly.md`（先 `write` 审批，再落盘）。
7. 问用户要不要归档：要归档才 `knowledge_write` 新建 `synthesis`：

```json
{
  "pageId": "kn_synthesis_weekly-2026-12-05",
  "operations": [
    {
      "kind": "createPage",
      "type": "synthesis",
      "title": "2026-W49 周报",
      "summary": "本周进展、风险与下周计划。",
      "source": "reports/2026-12-05-weekly.md",
      "body": "## 结论\n……\n\n## 论据\n……\n\n## 反例\n……\n\n## 未决问题\n……\n\n## 来源\n- reports/2026-12-05-weekly.md"
    }
  ]
}
```

**验收**：工作区文件存在、正文含五个必备段落；归档时返回页面 id 且
`knowledge_lint` 没有新增 KL-01/03。

**不要**：把周报直接写成 `wiki\syntheses\...`（绕过工具）；不要把整周聊天记录粘贴进周报。

---

## 2. 资料入库（Ingest）

**触发**：「把这份资料存进知识库」「导入这个链接」「整理一下我刚拖进来的文件」。

**步骤**：

1. 明确来源类型：工作区文件 / 文件夹 / http(s) 链接 / 粘贴文本。
   - 本地文件必须在工作区内；用户主动从对话框选的任意文件由 UI 直接落 raw，不经你手。
   - `docx` / `pdf` / `pptx` 先转 Markdown：用 `office-wps` 技能导出，再导入。
2. `knowledge_ingest` 一次一个来源（文件夹除外）：

```json
{"path": "notes/attention.md", "title": "注意力机制笔记", "tags": ["Transformer"], "compile": false}
```

3. 看返回：
   - `duplicate` → 已导入过，用返回的 `raw` 路径，**不要重编**。
   - `needsCompile=true` → 进下一步。
4. `knowledge_compile` `{"raw": "<上一步返回的 raw>"}`，一份一份来。
5. 看返回的 `pagesCreated` / `pagesUpdated` / `conflicts`：
   - `conflicts > 0` → 页面「争议与冲突」已标记，向用户说明哪两页冲突，不要私自裁决。
   - `knowledge_partial` → 说明哪些块没成功，问用户是继续（`force=false` 只补缺失）还是先看报告。
6. 可选：`knowledge_lint` 确认没有新增 KL-04/06。

**验收**：`knowledge_search` 能用关键词命中新页；`knowledge_list` 能看到 `updated` 变了。

**批量导入**：单次 ≤ 200 个文件，但**编译**按来源逐份做；不要一次 compile 一整批。

---

## 3. 知识体检（Lint）

**触发**：「体检一下知识库」「最近知识库有什么问题」。

**步骤**：

1. `knowledge_lint` `{"scope": "all"}` — 拿 21 条确定性结果（毫秒级）。
2. 按级别汇报：先 error（KL-01/02/03/04），再 warning（KL-05/06/07/09/13/19），
   最后 info。每条给 `页面 id + 一句怎么修`。
3. 语义检查（工具不做，你按下面清单人工做，结果只写报告）：
   - 同一事实在不同页面结论相反；
   - 页面结论被更新的来源推翻（`updated` 早于来源日期）；
   - 被多次提及但还没有页面的实体（缺页）；
   - 页面之间该链没链（缺链接）；
   - 明显的资料缺口（想回答但知识库里没有）。
4. 报告写到 `wiki\lint-<yyyy-MM-dd>.md`（用 `knowledge_write` 新建 `synthesis`，或用户要求时
   写工作区文件）。**不自动改页**。
5. 用户要求修的时候，逐条 `knowledge_write`，一条补丁一次审批。

**验收**：报告存在、分组清楚、每条可定位到页面 id；页面内容没有被顺手改掉。

**不要**：为了让报告变绿删页面；忽略项要写 `.state\lint-ignore.json`（`页面id|KL-xx`），
只在用户明确同意时加。

---

## 4. 每周知识摘要

**触发**：定时任务（每周日 20:00）或用户说「总结一下这周学到的东西」。

**步骤**：

1. `knowledge_list` `{}` — 取 `updated` 在本周内的页面（按 `updated` 倒序）。
2. 挑 3–8 页 `knowledge_read`，提炼：新增主题、被修正的结论、仍未解决的问题。
3. `knowledge_write` 新建 `synthesis`：`kn_synthesis_weekly-<date>`，
   标题「<年>-W<周> 知识摘要」，正文五段（结论 / 论据 / 反例 / 未决问题 / 来源），
   来源列本周触及的页面 id。
4. 在会话里给用户 5–8 行摘要，附页面 id。

**验收**：新页出现在 `knowledge_list(type=synthesis)`，`sources` 至少一条。

---

## 5. 收件箱整理（未编译 raw）

**触发**：定时任务（每日 18:00）或用户说「把还没整理的材料处理一下」。

**步骤**：

1. `knowledge_lint` `{"scope": "all"}`，只看 KL-08（raw 存在但未编译）。
   或 `knowledge_list` 对比 `sources` 找没有被任何页面引用的 raw。
2. 按导入时间排序，**一次最多 3 份**（控制成本与审批次数）。
3. 逐份 `knowledge_compile`；每份之间向用户报进度（「第 1/3 份完成，创建 2 页」）。
4. 有任何 `conflicts` 或 `knowledge_partial` 就停下来汇报，不要连着跑完。
5. 收尾：列出本轮处理的 raw 与结果；没处理的留在下一轮。

**验收**：每份成功的 raw 都有对应来源页；失败项有明确原因，且没有重试同一个调用。

**不要**：一次编译 10 份；把编译失败当成功；用 `write` 手工补页面。

---

## 6. 把一次会话归档进知识

**触发**：「把刚才的结论存进知识库」「归档这个调研」。

**步骤**：

1. 从会话里提炼：结论、关键论据、仍未解决的问题、外部来源链接。
2. `knowledge_ingest` 用 `text` 落 raw（标题用结论式短句，标签用主题词）；
   有原始链接时优先 `url` 导入。
3. `knowledge_compile` 编译，检查生成的 `source` 页与相关实体 / 概念页。
4. 汇总给用户：新建了哪些页、更新了哪些页、有没有冲突。
5. 用户要「以后能直接问」时，再确认 `agent.knowledge.enabled=true` 且页面 `status=stable`。

**验收**：`knowledge_search` 用当时的提问能命中；页面 `sources` 指向新 raw。

---

## 7. 查一条历史结论（带引用回答）

**触发**：「我之前关于 X 的结论是什么」。

**步骤**：

1. `knowledge_search` `{"query": "X", "limit": 8}`。
2. 挑 2–4 个最相关页 `knowledge_read`。
3. 回答格式：先给结论，再给 `[标题](kn:id)` 引用与来源 raw 路径；
   明确区分「知识库记录」与「你现在的新推断」。
4. 没有命中：说「知识库里没有关于 X 的记录」，并给两个选项——导入来源，或直接讨论。

**不要**：拿搜索摘要当结论；把不同页面的矛盾悄悄合并。

---

## 8. 改设置（受控）

**触发**：「关掉自动更新」「把并行的工具数调大」。

**步骤**：

1. `settings_get`（可带前缀）拿到当前值、类型、范围与 `updatedAt`。
2. 若用户没说具体值，先把可选范围念给用户，让其确认。
3. `settings_set` 带上 `expectedUpdatedAt`（并发校验）。
4. 报告：键、旧值 → 新值、是否立即生效（本表都是）、失败时的错误码与下一步。

**验收**：`settings_get` 再读一次值确实变了；`config.json` 的 `backups\config\` 多一份备份。

**不要**：手改 `config.json`；用 `pwsh` 跑脚本改配置；改 `agent.knowledge.root`（只读）。

---

## 9. 导出与备份

- 会话导出：走工作区导出入口（Markdown / JSON），不含 API Key。
- 知识库备份：整个知识根目录可直接复制（`wiki` + `raw` + `knowledge.json`）；
  `.state` 可删（会重建）。
- 写文件前的备份在 `%USERPROFILE%\.miaowu\backups\`；
  知识页历史在 `backups\knowledge\`（默认 20 版）。
- 迁移知识库位置：**只能走设置页**（设置 → 通用 → 个人知识 → 知识库位置），
  由宿主暂停编译 → 复制 → 校验 → 整体改名 → 切配置 → 重建索引，失败回滚。

---

## 10. 配方与定时任务的对应

| 配方 | 建议频率 | target |
|---|---|---|
| 知识体检（§3） | 每周一 09:00 | `new_once` |
| 每周知识摘要（§4） | 每周日 20:00 | `new_once` |
| 收件箱整理（§5） | 每日 18:00 | `new_once` |
| 周报（§1） | 每周五 17:00 | `new_once` |

定时任务的 prompt 要自带范围与禁令（见 `references/schedules.md` §6）；
任务不会「记住」你这次会话里的口头约定。
