# MiaoWu（喵悟）

MiaoWu 是一个本地优先的 Windows 桌面 AI 智能体工作台：把工作区文件、会话与模型调用放进同一个窗口，让智能体在你的目录里读文件、改代码、执行命令，每一步都可审批、可回溯。

当前版本：**v0.10.1**（功能高速开发中）。变更见 [CHANGELOG.md](CHANGELOG.md)。

## 下载

发布包见 [GitHub Releases](https://github.com/Twilightspark/MiaoWu/releases)，国内镜像见 [Gitee 发行版](https://gitee.com/bloodreed/MiaoWu/releases)；v0.10.1 提供管理员安装包：

- `MiaoWu-0.10.1-setup.exe`：管理员安装到 `%ProgramFiles%\MiaoWu`，双击后按提示提权；运行期不需要管理员。

安装包只需要 .NET Framework 4.8（Windows 7 SP1 及以上）。安装包默认**未签名**，SmartScreen 可能提示“未知发布者”。应用内「设置 → 关于 → 检查更新」读取这里的 latest release：已是最新时按钮直接显示「已是最新」，发现新版本先确认，再下载并拉起安装程序；通用页的「自动更新」默认开启，运行期间每 4 小时检查一次，静默下载完成后左栏设置按钮右侧出现更新入口。检查与下载都先走 GitHub 两次、再走 Gitee 镜像两次。

## 特性

- **工作区为中心**：左栏管理多个工作区与会话，中栏与智能体对话，右栏是工作台（开始页 / 文件 / 终端 / 版本）并能预览 Markdown、文本、代码、图片与 diff；启动时右栏默认收起，把问答放到最大（`Ctrl+J` 或问答头部按钮展开）。
- **右栏工作台**：展开右栏先看到「开始」页（三张功能卡：查看文件 / 新建终端 / 版本历史，标签行左侧常驻「开始」锚点）；文件页是工作区文件树，单击即在右栏预览；终端页是命令面板——每条命令仍走工具调度器，沿用当前会话的权限档位、审批与工作区命令沙箱，运行中可停止；版本页列出当前工作区的版本（时间 / 来源 / 文件数 / `+A −D` / 「当前」），选中可看变更文件并「恢复到此版本」，恢复前会先展示将修改 / 恢复 / 删除的数量，恢复前的状态也另存成一个版本。
- **工作区版本历史**：每个工作区在 `.miaowu\versions\` 里按内容哈希存快照——同一份内容只存一次，重复快照不写入；自动保存默认开启，每 10 分钟检查、编辑安静期过后才拍，每轮提问执行前也会拍一个检查点；版本只追加、可以命名分支与来回切换，回退先拍当前状态、再把结果拍成新版本，所以回退本身还能再回退。保留策略是最近 24 小时全留、之后按小时 / 天 / 周抽样，默认最多 400 个版本、2 GB。
- **新会话欢迎态**：品牌图标 + 标题与输入卡作为一组居中，输入卡最宽 720；发出第一条消息后整组滑回栏底。没有工作区时输入卡原地挡住并提示先在左栏选择，版式不跳动。
- **左栏可直接打理**：工作区置顶/重命名/清除会话/删除，会话重命名/置顶/归档/删除，文件重命名与删除（进回收站）；改动即时写回本地，右栏标签同步。
- **多模型接入**：支持 OpenAI-compatible 与 Anthropic Messages 两种协议，第三方预置与自定义供应商并存；模型可在设置中增删与热切换，也可按 Base URL 从 `/models` 一键获取，应用启动与首次引导完成后还会在后台自动补齐新模型；输入框右下的胶囊是「模型 / 推理等级」两级入口，胶囊上直接显示当前模型与等级，等级（Default / Low / Medium / High）只在模型支持思考时作为 `reasoning_effort` 随请求发送；API Key 使用 Windows DPAPI 加密保存在本机。
- **可读的对话**：用户消息是右对齐气泡，助手正文左对齐；工具调用与思考过程按轮折进一行「执行过程」，收起后显示「已完成，用时 N秒」（运行中「运行中，用时 N秒」），点开才看每一步；工具行用中文动作名、参数摘要与状态点，不再摊 JSON；过程行是纯文本行，悬停只把左侧图标换成展开箭头，没有灰底卡片。时间、模型与用量收在每条回答的尾部，会话标题旁显示累计运行时长，生成中还有本轮计时。消息流只在你看到底部时跟随新内容，往上翻不会被拉回；整列内容与输入卡同宽（最宽 720），正文、气泡与过程组的左右边缘都对齐输入卡，滚动条覆盖在内容之上、出现时不挤窄正文，滚到底与输入卡之间留 12 的呼吸区。
- **随时暂停与继续**：运行中的「执行过程」组右侧有「暂停」，点一下取消当前轮次但保留历史，发送键随即变成同一颗圆钮 + 播放图标（没有「继续」两个字），点一下就从断点接着做；应用崩溃或错误退出打断的会话，下次打开也停在「继续」，不丢上下文。继续不会往对话里塞一条「继续」提问：它发一条空消息开新一轮，消息流里只留一行轻量的「继续」和本轮用时。暂停后直接输入新内容会恢复成普通「发送」，发送即解除暂停。
- **输入框即命令台**：键入 `/` 调命令（`/compact` 压缩较早对话，`/plan` / `/work` 切计划模式），`@` 按路径引用工作区文件与目录；文件和图片在输入框里显示为 chip，图片随消息一起发送；工具行不再常驻计划 chip，计划模式只由这两条命令切换；输入卡下方三条读数（会话统计 / Token 用量 / 上下文已用）随时可查。
- **运行中发送先排队**：回答执行中继续发送不会打断当前对话，消息先排在输入卡上方（单条直接显示，多条收成「N 条排队消息」）；每行可编辑、撤回，或点纸飞机「插入当前会话」在当前步骤之后的下一步生效；最多排队 4 条，停止 / 暂停清空。
- **设置与关闭行为**：设置分为通用 / 模型 / 宠物 / 关于四页；通用页提供外观、语言（预留）、关闭行为、自动更新与「流程审批（每次询问 / 从不询问）」「任务目标（关闭 / 自动续跑）」，关闭可选“每次询问 / 退出应用 / 后台运行”；宠物页把桌宠的显示、大小、置顶与自动睡觉收进「基本 / 行为」两组，改完立即生效；关于页显示当前版本，「检查更新」读取 GitHub Releases 的最新发布，按钮内用旋转图标表示检查 / 下载，已是最新时改为「已是最新」，否则确认后下载并拉起安装程序；托盘不可用（受限权限）时降级为最小化到任务栏并给出提示。
- **会话权限与命令沙箱**：输入框工具行左侧的权限胶囊是「默认权限 / 完全权限」两档——默认权限把 `pwsh` 放进受限令牌 + 目录 ACL 的沙箱，命令不再逐次弹审批、写工作区之外会被系统拒绝，写文件仍按审批策略；完全权限跳过审批，但切过去要先过一次危险提示。只读能力由计划模式（`/plan`）提供，权限档位只决定审批、不再裁工具清单。档位只作用于当前会话，新会话与重启回到「默认权限」。
- **工具调用与审批**：读写文件、搜索、执行命令都经过路径沙箱与风险分级；审批以右下角通知出现（标题带风险级别，可就地展开 diff），允许一次 / 本会话允许 / 拒绝，不打断消息流；写文件自动备份，可撤销，缺父目录会自动创建；工具失败会附一句可执行的下一步建议（超时改用抓取、路径不存在先 `glob`、被拒不要原样重试），同一调用连续失败第 2 次起明确提示停手。文件读写只认严格 UTF-8（读取时剥离 BOM、写入不写 BOM），命令输出按 UTF-8 解码，抓取按响应头 charset 解码。
- **自主推进**：模型可以把一段任务写成会话目标并自动续跑，开启计划模式后先出计划再执行；需要选择时用右下角提问（选项即动作、可跳过），也能创建定时任务、跑后台命令、搜索与抓取网页。
- **定时任务**：左栏时钟图标把中/右栏换成任务页——左侧按已开启 / 已暂停 / 已结束 / 全部筛选与搜索，右侧用分组卡片编辑名称、内容、执行位置、关联工作区、执行模型、推理等级、重复（仅一次 / 每天 / 每周 / 每月 / 自定义）、间隔、星期、时间与只读时区，并查看每次投递的运行记录；已有任务的立即执行、暂停 / 恢复与删除收进 `⋯` 菜单。
- **能力市场**：左栏底部入口打开整页技能管理——工作区技能与继承的用户级技能同列并标来源，可搜索、导入技能文件夹、按当前工作区启用 / 停用；详情里能看简介、使用方式、来源路径、包含文件与诊断，也能只读浏览 `SKILL.md` 正文。停用只影响模型的下一次请求，`skill` 工具与页面共用同一份目录。
- **后台任务看得见**：会话标题行在「⋯」左侧显示「N 个任务」（有任务在跑时只报运行数并带呼吸点），点开是 340 宽下拉，分「运行中 / 已结束」两组，能看到命令、状态与耗时，直接读实时输出、停止任务，或清空已结束记录。
- **桌面宠物（默认关闭）**：托盘右键的「桌面宠物」或设置 → 宠物打开后，桌面上多一只透明窗口的猫——待机时呼吸起伏，点它弹跳一下，拖它能换位置并记住，空闲到设定时间躺下入睡，之后任何一次键鼠输入都会把它叫醒；大小可调、可以置顶。当前会话一开跑，它会切到「思考」，工具执行时转「干活」，一轮结束播一次「完成」或「出错」；设置 → 宠物还能按需安装远程动作包（额外待机与点击彩蛋，校验 SHA-256 后落到用户目录）。窗口无焦点、点击按逐帧占用格判定，点在透明处会穿到下面的窗口；拖起来甩一下它会飞出去、撞到屏幕边缘弹回来，落地压扁；在它身上点右键可以打开主窗口或把它收起来。判断“你在不在”只读系统最后一次输入的时间戳，不装钩子、不读按键内容。
- **首次启动引导**：主窗口内两栏完成第一个工作区与可选模型供应商；完成前不进入三栏。
- **本地数据**：配置、会话与审计日志保存在本机（`用户目录\.miaowu`），不依赖云端服务。
- **Windows 7 友好**：基于 .NET Framework 4.8，无需额外运行时。

## 技术栈

- WPF + .NET Framework 4.8，运行时仅依赖 BCL，不引入运行时 NuGet 依赖
- C# 7.3，MVVM
- 测试：xUnit

## 环境要求

- Windows 7 SP1 及以上（x64 / x86）
- .NET Framework 4.8
- 构建：.NET SDK 8/9 或 Visual Studio 2022
- 打包：Inno Setup 6（可选）

## 构建与运行

```powershell
dotnet build MiaoWu.sln -c Debug -m:1
```

产物位于 `src\MiaoWu.App\bin\Debug\net48\MiaoWu.exe`。

也可以直接用脚本：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build.ps1
powershell -ExecutionPolicy Bypass -File scripts\test.ps1
```

`-m:1` 用于受限环境：多节点 MSBuild 依赖命名管道，在被限制的沙箱或 CI 中可能静默失败。

## 目录结构

```text
src/MiaoWu.App             # WPF 界面、视图模型与平台服务
src/MiaoWu.Core            # 领域模型与智能体运行时
src/MiaoWu.Infrastructure  # 存储、模型接入、工具、日志
tests/MiaoWu.Tests         # xUnit 测试
scripts/                   # 构建、测试与发布脚本
installer/                 # Inno Setup 安装脚本
```

## 安装包

`scripts\publish.ps1` 执行 Release 构建；检测到 Inno Setup 6 时生成管理员安装包：

- `.artifacts\installer\MiaoWu-0.10.1-setup.exe`：**管理员安装**（`%ProgramFiles%\MiaoWu`），
  **双击即弹 UAC**（`publish.ps1` 编译后用 `scripts\patch-setup-manifest.ps1` 把 SetupLdr 清单改成
  `requireAdministrator`，Windows 在进程创建时就提权）；.NET Framework 4.8 检测，开始菜单 /
  可选公共桌面与开机启动，卸载时询问是否保留 `%USERPROFILE%\.miaowu`；装完以原用户身份启动，
  运行期不需要管理员。
- `.artifacts\installer\MiaoWu-0.10.1-setup-offline.exe`：**全量包**，内嵌 .NET Framework 4.8 离线安装程序
  （约 105 MB）。目标机缺 4.8 时，安装器在「准备安装」阶段静默装好 4.8 再继续；已有 4.8 的机器只多背体积，
  不会重复安装。生成方式：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\fetch-dotnet-redist.ps1   # 下到 .artifacts\redist\
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Configuration Release -BundleDotNet
```

`fetch-dotnet-redist.ps1` 只接受微软签名的 `ndp48-x86-x64-allos-enu.exe`（也可以手动下载后放到 `redist\`
或 `.artifacts\redist\`，或用 `-DotNetRedist <路径>` 指定）。全量包里的 4.8 安装程序不做二次压缩（本身已压缩，
再套 lzma2 只多花编译时间），所以体积≈小包 + 105 MB。

⚠️ Windows 7 自带 .NET 4.8 的前提是系统已装 SHA-2 代码签名支持更新（`KB4474419`、`KB4490628`）；
没装的话 4.8 安装程序会直接失败，安装器会把退出码和日志路径（`%TEMP%\ndp48-install.log`）显示出来。

Inno Setup 装在非默认目录时，先设 `INNO_SETUP_DIR` 指向安装目录或 `ISCC.exe`，例如
`$env:INNO_SETUP_DIR="D:\Software\tools\Inno Setup 6"`。

安装器启动时报 `Setup was unable to create the directory "...\Temp\is-*.tmp"`（Error 5）是老版本的
症状：SetupLdr 要先把安装器副本解到 `%TEMP%`，低完整性进程（受限终端、沙箱、部分安全软件）写不了
Medium 标记的 Temp。现在 `setup.exe` 的清单是 `requireAdministrator`，双击会在进程创建时先弹 UAC，
解包发生在高完整性进程里；万一某个启动入口仍然绕过提权，用
`Start-Process -FilePath <setup.exe> -Verb RunAs` 手动提权启动。
从旧版**每用户安装**升级到这版之前，先在「应用和功能」里卸载旧版（旧版装在 `%LOCALAPPDATA%\Programs\MiaoWu`）。

## 签名

构建产物默认**不签名**：`scripts\publish.ps1` 不调用签名工具，`MiaoWu.exe`、安装包与卸载程序都保持未签名
（UAC 与 SmartScreen 会显示“未知发布者”）。需要签名时手工执行：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\sign.ps1 -Path src\MiaoWu.App\bin\Release\net48\MiaoWu.exe
powershell -ExecutionPolicy Bypass -File scripts\sign.ps1 -Path .artifacts\installer\MiaoWu-0.10.1-setup.exe
```

- **开发自签名**：`powershell -File scripts\sign.ps1 -CreateDevCertificate` 生成
  `.artifacts\signing\miaowu-dev.cer` 与 `miaowu-dev.key.json`。私钥用 `RSAParameters` 读文件、
  `CopyWithPrivateKey` 组合，不写用户证书存储，所以在受限终端里也能签。
- **让签名变 Valid**：`powershell -File scripts\trust-dev-cert.ps1` 把证书装进“当前用户”的
  **受信任的根证书颁发机构**与**受信任的发布者**（不需要管理员）。不装的话签名状态是
  `UnknownError`（根证书不受信任），UAC 仍显示“未知发布者”。
- **正式发布**：用 `-PfxPath` / `-PfxPassword`（或环境变量 `MIAOWU_SIGN_PFX` /
  `MIAOWU_SIGN_PFX_PASSWORD`）指向 CA 签发的代码签名证书。**自签名证书不能解除 SmartScreen 的
  “未知发布者”**，对外分发必须换成 OV/EV 证书。
- **卸载程序**：默认不签。要给 `unins000.exe` 也签名，需要在 `installer/MiaoWu.iss` 里自行启用
  `SignTool` 与 `SignedUninstaller`，并在编译时传 `/DSIGN`。

## 权限模型

MiaoWu 运行时**不需要管理员**：安装目录只读，所有可写内容都在当前用户自己的目录里。

| 目录 | 谁写 | 需要的权限 | 谁创建 |
|---|---|---|---|
| `%ProgramFiles%\MiaoWu` | 安装器（提权） | 用户只读 + 执行即可 | 安装器 |
| `%USERPROFILE%\.miaowu`（含 `logs` / `cache` / `backups` / `exports` / `skills` / `attachments`） | 应用 | 当前用户修改 | 首次启动时应用 |
| `<工作区>\.miaowu`（含 `sessions` / `attachments` / `cache` / `skills`，默认隐藏） | 应用 | 当前用户修改 | 首次打开工作区时应用 |
| `%TEMP%` | 安装器（解包）、命令工具（临时脚本） | 当前用户修改 | 系统 |

- 应用在创建全局 `.miaowu` 与工作区 `.miaowu` 时逐个目录做写探针；不可写时先尝试给当前账户补一条可继承的
  完全控制 ACE，仍失败就以“当前账户无法写入目录：…”失败退出，不再等到写日志 / 写会话时才报错。
- 判断权限问题先跑目录自检（普通桌面、非提权终端）：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\check-folders.ps1 -Workspace D:\work\demo
```

输出 `FOLDER_OK` / `FOLDER_DENIED` 与当前进程完整性级别（`Low` 表示已被降权，此时的 DENIED
不代表目录真的没权限）。

## 许可

本项目采用 Apache License 2.0，详见 [LICENSE](LICENSE)。
