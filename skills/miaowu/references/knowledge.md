# 个人知识库：结构、流程与体检

知识库是一套持续维护的 Markdown 页面，加上一份不可变的 raw 来源与宿主派生索引。
它的范式是 **LLM Wiki**：在摄入时编译（把新来源整合进现有页面），而不是查询时临时拼 RAG。

三层：

- **raw**：用户策展的原始素材，不可变，模型只读。
- **wiki**：模型生成并维护的页面（来源 / 实体 / 概念 / 对比 / 综合 / 查询 / 模板）。
- **schema**：本页与 `references/tools.md`，规定怎么组织、怎么编译、怎么体检。

---

## 1. 目录布局

```text
<知识根>\                      # 同时是一个工作区（含 .miaowu\ 会话与索引）
├─ wiki\                       # 全部知识页：md，可任意嵌套子文件夹
│  ├─ index.md                 # 人类目录（编译器维护）
│  ├─ log.md                   # 只追加操作日志
│  ├─ overview.md              # 顶层综述（唯一一页）
│  └─ <自定义子目录>\<slug>.md  # 位置自由，类型只认 frontmatter
├─ entities\                   # 实体页：md + frontmatter，与 wiki 页互链
├─ queries\                    # 有价值的问答页
├─ template\                   # 用户模板（md / txt / docx / xlsx / pptx），只存放不索引
├─ raw\
│  ├─ 2026\12\<sha8>-<slug>.md # 不可变原文
│  └─ assets\<sha8>.<ext>
├─ .state\
│  ├─ pages.json               # 宿主派生：页面清单
│  ├─ links.json               # 宿主派生：内链图
│  ├─ search.json              # 宿主派生：倒排索引
│  ├─ raw.json                 # 宿主派生：raw 清单
│  ├─ jobs\<jobId>.json        # 编译断点
│  ├─ lint\latest.json         # 最近一次体检报告
│  └─ lint-ignore.json         # 被忽略的「页面id|KL-xx」
├─ .trash\                     # 回收站目录（工具不写；保留目录契约）
└─ knowledge.json              # 库标识、schemaVersion
```

`.state` 是派生数据，删掉会重建；**不要**手工编辑（会与内存索引不一致）。
`template\` 不参与扫描、检索与体检——它只是给人看的文件模板库。
`entities\` 与 `queries\` 会被扫描成页面，和 `wiki\` 里的页共用同一份 id、链接与检索。
默认位置 `%USERPROFILE%\.miaowu\knowledge`；`agent.knowledge.root` 为空即默认。

---

## 2. 页面类型

7 类知识页 + 1 类模板。**类型只认 frontmatter 的 `type`，不靠目录**：`wiki\` 内可任意嵌套子文件夹，
只有实体页默认进根下的 `entities\`、问答页默认进 `queries\`（位置只是约定，KL-16 只给提示）。

| 类型 | 默认位置 | 用途 | 必备二级标题 |
|---|---|---|---|
| `overview` | `wiki\overview.md` | 顶层综述（全库唯一） | 概览、主题地图、最近变化 |
| `source` | `wiki\<slug>.md` | 一份来源的摘要与要点 | 摘要、要点、引用、影响页面 |
| `entity` | `entities\<slug>.md` | 人 / 组织 / 产品 / 地点 | 是什么、关键事实、关系、来源 |
| `concept` | `wiki\<slug>.md` | 概念 / 方法 / 技术 | 定义、要点、争议与冲突、相关、来源 |
| `comparison` | `wiki\<slug>.md` | 两个及以上对象对比 | 对比表、结论、适用条件、来源 |
| `synthesis` | `wiki\<slug>.md` | 跨来源综合、周报、专题 | 结论、论据、反例、未决问题、来源 |
| `query` | `queries\<slug>.md` | 回存的问答 | 问题、回答、引用、生成时间 |
| `template` | `template\<slug>.md` | 周报 / 月报 / 会议纪要 / 复盘 | 适用场景、写作要求、结构 |

模板目录**不参与扫描、检索与体检**；它是给人直接取用的文件模板（md / txt / docx / xlsx / pptx 都行）。

---

## 3. Frontmatter

YAML 子集：`key: scalar`、`key: [a, b]`、块列表、ISO 时间。解析器自写；
未知键保留原文并在体检里提示（KL-01），不静默丢弃。

| 字段 | 必填 | 说明 |
|---|---|---|
| `schema` | 是 | 固定 `1` |
| `id` | 是 | `kn_<type>_<slug>`，全库唯一 |
| `type` | 是 | 8 个取值之一 |
| `title` | 是 | 显示标题；重命名只改它，`id` 不变 |
| `summary` | 是 | 一句话摘要 |
| `aliases` | 否 | 别名 / 英文名（搜索与匹配都用） |
| `tags` | 否 | 自由标签 |
| `status` | 是 | `draft` / `stable` / `stale` / `archived` |
| `confidence` | 否 | `low` / `medium` / `high` |
| `created` / `updated` | 是 | ISO 时间（带时区） |
| `sources` | 是 | raw 相对路径，至少一条（模板可为空） |
| `related` | 否 | 相关页 id |
| `scope` | 否 | `personal` / `workspace:<id>` |
| `review` | 否 | `none` / `pending` / `approved` |
| `output` | 否 | 仅模板：`markdown` |
| `variables` | 否 | 仅模板：变量名列表 |

示例：

```markdown
---
schema: 1
id: kn_concept_attention-mechanism
type: concept
title: 注意力机制
summary: 用 QKV 加权聚合序列信息的建模方式。
aliases: [Attention, 注意力]
tags: [深度学习, Transformer]
status: stable
confidence: high
created: 2026-11-20T10:12:00+08:00
updated: 2026-12-02T19:20:00+08:00
sources:
  - raw/2026/11/3f9c1a2b-attention-is-all-you-need.md
related: [kn_entity_transformer]
---

## 定义
……（来源：raw/2026/11/3f9c1a2b-attention-is-all-you-need.md §3.2）

## 要点
- ……

## 争议与冲突
- ⚠ ……

## 相关
- [[kn_entity_transformer|Transformer]]
```

写作要求：

- 每个断言都要能追到来源；正文里写 `（来源：raw/... §x）`，`sources` 是权威清单。
- 一个页面只讲一件事；超过 8 个来源时建议拆成 `synthesis`，不自动拆。
- 有矛盾时写进「争议与冲突」并把 `review` 置 `pending`，**不覆盖**原有结论。
- 不确定的内容降级为 `draft` 或 `confidence: low`，不要写成 `stable`。

---

## 4. 链接与引用

- 内链 `[[id|label]]`，支持 `[[id#section]]`；一律用 id，不写 `../` 相对链接。
- 外链是普通 Markdown，交给浏览器。
- `related` 与正文内链都由宿主解析成 `links.json`；断链是 KL-04，孤儿是 KL-05。
- 页面重命名只改 `title`；旧 slug 写进 `aliases` 与 `.state/redirects.json`。

---

## 5. 索引与日志

- `wiki\index.md`：编译器维护的人类目录，按类型分组，每页一行
  「链接 + 摘要 + 更新日期」。**不要手改**——下次编译会重写。
- `wiki\log.md`：只追加，条目固定前缀：
  `## [2026-12-02] ingest | 标题`，正文一行说明做了什么（编译 / 补丁 / 体检）。
- `.state\pages.json` / `links.json` / `search.json`：宿主派生，供 UI 搜索与体检；
  删除即重建（页面与工具在索引损坏时会自动重建）。

`search.json` 形状：`{"version":1,"docCount":n,"avgLength":x,"terms":{"注意":[[pageIndex,tf],...]}}`。

---

## 6. slug 与文件

- `id = kn_<type>_<slug>`；英文标题取 kebab-case，中文标题取 SHA-256 前 6 位十六进制；
  撞名追加哈希前 4 位。
- 文件名 = slug + `.md`；`RelativePath` 用反斜杠（`wiki\concepts\attention.md`）。
- 同标题重复：先合并进已有页，不新建。
- raw 文件名：`raw\<yyyy>\<MM>\<sha8>-<slug>.md`，`sha8` 是内容 SHA-256 前 8 位。

---

## 7. 编译流水线（`knowledge_compile`）

宿主执行，模型只提供 raw 路径；模型只产出补丁，不直接改文件。

1. **分块**：按 Markdown 标题切，段落补齐到 1200 tokens、重叠 120；单来源 ≤ 12 块。
2. **抽取**：每块一次模型调用，返回严格 JSON（summary / entities / claims / questions）；
   `quote` 必须能在原文精确找到，否则该块失败并重试一次。
3. **匹配**：标题 / 别名精确命中 → 标签 + BM25 → 正文 BM25 前 5 → 1 跳邻居。
4. **计划**：生成补丁（create / append / replace / setMeta / addLink），每个补丁带 `BaseHash`。
5. **复核**：按复核模式决定直接应用还是进待处理（`review: pending`）。
6. **应用**：单写者串行；写前备份；临时文件 + 原子替换；失败回滚。
7. **校验**：跑确定性体检，写 `.state\jobs\<jobId>.json` 断点。
8. **记录**：更新 `index.md` / `log.md` / `overview.md`，返回触及页数、tokens、耗时。

匹配与合并规则：

| 情况 | 处理 |
|---|---|
| 标题 / 别名完全命中 | 更新该页 |
| BM25 ≥ 8.0 且标题相似度 ≥ 0.6 | 更新该页 |
| 语义重复（同一事实） | 不追加，只更新 `sources` / `updated` |
| 更细的补充 | 追加到对应 section 末尾 |
| 与现有结论矛盾 | 写「争议与冲突」，`review: pending`，不覆盖 |
| 来源 > 8 | 建议拆成 `synthesis`（不自动拆） |

失败处理：

| 失败 | 返回 | 处理 |
|---|---|---|
| 某块输出非法 JSON | 该块重试一次；仍失败标 `knowledge_partial` | 继续其余块 |
| 页面哈希冲突 | `knowledge_conflict` + 当前 hash | 重新读页再计划 |
| 磁盘满 / 只读 | `knowledge_io_error` | 只读模式，告诉用户 |
| 超时 | `knowledge_partial` + jobId | 用 jobId 续跑或分批 |

---

## 8. 检索与回答

`knowledge_search` 用宿主倒排索引（CJK bigram + BM25），不调模型。
返回 `id / title / summary / type / status / updated / snippet / score / matchedBy`。

回答顺序（技能规定，不要跳步）：

1. `knowledge_search` 找 3–8 个候选。
2. 选 2–4 页 `knowledge_read`（按字节预算截断，大页先读关键段）。
3. 回答带 `[标题](kn:id)` 引用；区分「知识库结论」与「推断」。
4. 找不到就明说，可建议导入新来源。

默认只读：提问不新建 / 不修改页面；只有用户明确「归档 / 存为查询页」才 `knowledge_write`。

---

## 9. 确定性体检的 21 条

宿主毫秒级检查，不调模型；报告写 `.state\lint\latest.json`，工具与左栏提醒点共用同一份服务。

| 码 | 检查 |
|---|---|
| KL-01 | frontmatter 缺失 / 解析失败 / 未知键 |
| KL-02 | `id` 缺失、格式不对或全库重复 |
| KL-03 | `type` / `status` 取值非法 |
| KL-04 | 断链：`[[id]]` 或 `related` 指向不存在的页 |
| KL-05 | 孤儿：没有任何反向链接、也不在 `index.md` 里 |
| KL-06 | 索引缺行 / 多行 / 与页面不一致 |
| KL-07 | `sources` 指向的 raw 不存在 |
| KL-08 | raw 存在但从未编译（缺页面或 `review` 未处理） |
| KL-09 | 正文引用与 `sources` 清单不一致 |
| KL-10 | 标题重名（两个页同一个 title） |
| KL-11 | 空页：正文没有实质内容 |
| KL-12 | 过大：单页超过体积上限 |
| KL-13 | 过期：`updated` 早于阈值 |
| KL-14 | `status: stale` 但仍有页面链接它 |
| KL-15 | 编码：不是严格 UTF-8 |
| KL-16 | 位置建议：实体页不在 `entities\`、问答页不在 `queries\`（提示级，不阻塞） |
| KL-17 | 用户段落（笔记 / 我的看法 / 待办）被覆盖或缺失标记 |
| KL-18 | 自链：页面链接自己 |
| KL-19 | `related` 不对称 / 指向自己 / 指向 archived |
| KL-20 | 派生索引损坏（`pages.json` / `links.json` / `search.json`） |
| KL-21 | 模板缺 `variables`，或正文用了未声明的 `{{var}}` |

处理原则：

- 先修 KL-01/02/03（结构），再修 KL-04/05/06（链接与索引），最后处理语义类。
- 已忽略的条目持久化在 `.state\lint-ignore.json`（`页面id|KL-xx`），由用户维护，工具不提供忽略动作；
  **不要**为了让报告变绿删页面。
- 报告只是报告：语义检查结论写 `wiki\lint-<date>.md`，不自动改页。

---

## 10. 模板与周报

- 模板放在 `template\`（md / txt / docx / xlsx / pptx，只存放、不扫描、不索引）；内置周报 / 月报 /
  会议纪要 / 复盘在用户首次展开「个人知识」时复制（`EnsureTemplates`），之后归用户所有。
- 取模板正文：知识根就是工作区，用 `read` 直接读 `template\<name>`；`knowledge_list(type=template)` /
  `knowledge_read` 只覆盖 `wiki\` 里 `type: template` 的页面，看不到 `template\` 下的文件。
- 按模板生成内容是一个普通会话轮次：读模板、按变量填内容、`write` 到工作区
  `reports\<date>-<name>.md`；需要归档时再 `knowledge_write` 写成 `synthesis`。
- 模板不参与语义冲突检查，只做 KL-21。

周报模板结构见 `docs/01-features.md` 附录 C；变量通常是
`period_start` / `period_end` / `audience`。

---

## 11. 历史、回收站与迁移

- `knowledge_write` / `knowledge_compile` 写入前由宿主备份旧版到全局
  `backups\knowledge\...`，默认保留 20 版（`agent.knowledge.historyVersions`）。
- 旧版按路径备份在全局 `backups\knowledge\...`，可回滚；界面没有单独的「历史」入口。
- 工具不提供删除页：要删由用户在文件管理器里删（知识根就是工作区），宿主不拦；raw 删除默认禁止，
  页面仍引用时先处理引用。
- 迁移知识位置**只能走设置页**（复制 → 校验文件数与字节 → 整体改名 → 切配置 → 重建索引，
  失败回滚）。`settings_set` 对 `agent.knowledge.root` 返回 `settings_denied`。

---

## 12. 成本与上下文

- 编译按块计费：单来源 ≤ 12 块、≤ 24 页、≤ 24k 输入 tokens/次。
- `knowledge_read` 默认只返回摘要 + 命中段；大页用 `maxBytes` 递进。
- 同一 raw 哈希不重编；页面摘要缓存 7 天。
- 任务结束记录 `tokensIn / tokensOut / calls / duration`；回答里不要复述这些读数，
  除非用户问成本。

---

## 13. 与本技能其它页的分工

- 参数与错误码 → `references/tools.md`
- 设置键（`agent.knowledge.*`）→ `references/settings.md`
- 定时维护配方 → `references/recipes.md`
- 报错处理 → `references/troubleshooting.md`
