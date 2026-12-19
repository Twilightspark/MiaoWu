# 喵悟 MiaoWu

[首版 A 已通过三端工程验收](docs/runs/2026-12-15-A14-win7.md)。[B 阶段逐卡通过](docs/runs/2026-12-16-B-stage.md)。[产品目标](docs/12-product-vision.md) · [插件架构](docs/13-plugin-architecture.md) · [最小聊天设计](docs/11-local-agent.md) · [进度](docs/STATUS.md)。

Qt Core 启动器支持 `--help`、`--version` 和 `--smoke-test`。直接启动在内核安装前报告诊断并返回 3。未知参数或多余参数返回 2。冒烟在 Qt Core 事件循环启动并退出后返回 0。

## D-M1 与 E-M1

阶段验收通过。Windows 与 Debian 完成真实模型扩展切换和项目长对话。Win7 SP1 x64 单核在帮助组合出现推理超时，组合回归使用确定性模型，另以真实模型验证缓存命中与超窗淘汰。三端均已验证压缩中断、撤权和恢复后续写。

按受信候选目录切换助手、模型和页面。使用能力管理窗口核对清单、依赖、版本与设置项，勾选诊断可以查看启动器输出，关闭后清空。切换前先关闭工作区，再检查新目录和独立取得的清单摘要。回退时重新选择原候选。默认六包不启用项目扩展或远程服务。

| 入口 | 用法 |
|---|---|
| 能力管理 | 运行 `mw_ui_capabilities`，选择解压后的候选目录，输入配置名和已核对的 candidate.json SHA-256。C05、D01–D03、D05 聊天使用 `c05-trial`，独立查看使用 `d04-viewer`，自定义模型使用 `d-model` |
| 离线扩展 | 从干净的 C05 试用目录分别运行 `scripts/d01_skill_package.py` 或 `scripts/d02_search_package.py`。D05 直连助手基于 D01，D03 查看器基于 D02。运行脚本时加 `--help` 查看参数。装配完成后再把已验证的外部 GGUF 放入需要它的候选目录 |
| 模型配置 | 用 `python scripts/d_provider_presets.py models` 查看可选模型，用 `python scripts/d_provider_presets.py list` 查看完整预设。自定义连接由 `scripts/d_model_package.py` 显示配置指纹，再以 `--approve` 装配。凭据通过命名环境变量提供 |
| 工作台账号目录 | 欢迎页和设置可授权获取账号模型列表。工作台每次启动都会后台更新具备有效凭据的授权目录。可用 `python scripts/p_workbench_provider_package.py STAGE OUTPUT PLATFORM` 组装独立受管对话包。Windows 组包需要已验收的 Win7 TLS 运行库。 |
| 项目会话 | `scripts/e01_project_package.py` 接受目录或项目 ID，支持 `--session` 与可选的 `--context-binaries`。自动摘录保留早期和近期用户原文片段以及日志序号 |
| 离线维护 | 关闭工作区后，用 `mw_session_maintenance` 列出会话、建立分支和操作快照。用 `mw_knowledge`、`mw_memory` 管理带修订号的本地资料 |

### 在线模型的验证范围

工作台每次启动都异步刷新已授权的账号列表，即使缓存仍有效。刷新失败时保留上次成功的列表。列表中出现的模型还需有匹配的聊天配置才能用于对话。

| 产品 | 账号列表 | Windows 网关已验证两轮中文对话与客户端取消的模型 |
|---|---|---|
| DeepSeek | 支持 | `deepseek-flash` |
| 小米 MiMo | 支持 | `mimo-v2.6-flash` |
| OpenCode Go | 支持 | `deepseek-v4.1-flash` |
| 智谱国内通用 API | 使用内置目录，账号列表接口待核实 | `glm-5.4` |
| MiniMax 国内开放平台 | 支持 | `MiniMax-M3`（Messages） |
| Kimi 国内开放平台 | 支持 | 暂只开放列表。K3 多轮需要保留推理历史，工作台尚未支持 |

### 项目会话与离线维护

项目组合使用当前构建的 bin 作为 `--context-binaries`。通过项目文件夹注册或从迪迪按 ID 解析后，选择生成的目录即可打开对应项目。聊天页输入会话名后点击打开或新建，输入 `notes 4` 后点击分支可从已完成的第 4 条记录建立 notes。知识和记忆按钮使用当前输入的关键词查找本地原文，显示修订和 UTF-16 偏移。撤销后下次刷新清除引用。资料引用与模型对话隔离，手工复制到聊天中的内容属于独立会话记录。

自动摘录保留前两条和最近四条普通用户输入、最近八条以约束、更正、待办或 Constraint、Correction、Pending 加冒号开头的输入，各至多 96 个 UTF-8 字节。原日志保持完整。模型另按实际分词淘汰超出窗口的完整历史轮次。该规则不能保证任意自然语言约束都被保留。

运行 `python scripts/verify_m1.py --help` 查看独立验收入口。默认执行扩展切换，`--project` 执行长会话和恢复。资源受限的来宾可使用 `--replay` 明确选择确定性模型，真实后端需另测 `mw_model_local --probe` 和 `--probe-window`。验收包仅用于合成数据，不作用户安装包。

备份 v2 校验整份清单和逐文件摘要。旧版 v1 试验包需从原库重新导出。导出时提供最后一个参数可一并保存对应范围的知识和记忆。以下命令中的路径使用绝对路径，恢复目标需为新目录。

```text
mw_session_backup export user personal STORAGE OUTPUT STATE
mw_session_backup restore user personal OUTPUT NEW_STORAGE
mw_session_backup restore-profile user personal OUTPUT NEW_USER_PROFILE
mw_session_backup export project PROJECT_ID STORAGE PROJECT_OUTPUT STATE
mw_session_backup restore-profile project PROJECT_ID PROJECT_OUTPUT NEW_PROJECT_PROFILE
mw_session_backup restore project PROJECT_ID PROJECT_OUTPUT NEW_PROJECT_STORAGE
mw_project bind-restored REGISTRY NEW_PROJECT_STORAGE NEW_FOLDER
```

构建后可用 Python 3.11 或更高版本运行 `scripts/verify_e01.py`、`scripts/verify_e03.py` 和 `scripts/verify_e04.py`，首个参数为平台构建目录下的 bin。用 `scripts/verify_de_compositions.py --help` 查看跨插件验收参数。

## 双工作区回声演示

验收构建完成后运行 Windows 的 build/windows/stage/MiaoWu.exe --demo，或 Debian 的 build/debian/stage/MiaoWu --demo。两个窗口分别属于 wsA 和 wsB。点击「打开回声演示」，输入文字并发送。关闭任一窗口会回收其桌面、页面和回声进程，另一个窗口可以继续使用。

演示使用编入内核的受信清单与锁。A13 已接入受信离线安装槽的选择、试运行和回退。维护命令与发布索引见 [恢复设计](docs/04-recovery.md)。

## 平台与构建

Windows 7 SP1 x64 为最低运行目标。A01–A07 已通过 [G0.1 三端兼容评审](docs/runs/2026-12-15-G0.1-review.md)，A、B 的实测范围见[进度](docs/STATUS.md)，C-M1 覆盖最小离线聊天和三种可选协议的离线回放。构建和部署要求见 [Windows 兼容方案](docs/09-windows.md)。

工程采用 C++17、Qt 5.15、CMake 3.24 或更高版本以及 Ninja。Windows 使用 Qt 5.15.2 和 MinGW GCC 8.1 x64。Debian 13 使用系统 g++ 和 Qt 5.15 开发包，另需 `xvfb-run` 执行验收。

| 平台 | 开发构建 | 构建并验收 |
|---|---|---|
| Windows PowerShell | `.\scripts\build.ps1` | `.\scripts\build.ps1 -Test` |
| Debian | `bash scripts/build.sh` | `bash scripts/build.sh --test` |

Windows 的 Qt 安装根目录默认是 `D:\Software\IDE\QT`，可用 `-QtRoot` 改为同结构的安装目录。开发构建产物位于 `build/windows/src/app` 和 `build/debian/src/app`。Windows 验收另在 `build/windows/stage` 暂存可执行文件及运行库，并用只含系统目录的 PATH 复验。验收使用临时隔离的用户和工作目录。

本地设计、任务和实施记录见 [项目进度](docs/STATUS.md)。

## 受信组合启动

`MiaoWu --profile NAME SHA256` 从安装目录加载 `profile-NAME.json`。由发行方提供摘要，对应文件和受管程序需放在已受信的安装目录。启动器预检锁、清单、程序摘要、权限与参数后交给现有运行时。组合 ID 对应稳定的用户数据目录，同一组合由运行锁防止重复启动。

`scripts/c02_package.py` 生成验收组合，使用独立的 `--check-profile` 入口和隔离数据目录。验收模拟总线退出，核对新一代就绪和残留进程。部署格式与字段见 [C02 实施记录](docs/runs/2026-12-16-C02.md)。

## 本机模型

C04 提供可选的 CPU 推理插件。使用 `scripts/prepare_c04_backend.py` 准备固定依赖，使用 `scripts/fetch_c04_weights.py build/models` 下载并校验权重。将批准的 GGUF 与 C04 安装组合放在同一目录。启动和三端验证命令见[C04 记录](docs/runs/2026-12-16-C04.md)。

C05 从当前构建生成独立试用包和验收包。将已校验的 GGUF 放进试用包解压目录，再运行 `chat.cmd` 或 `chat.sh`。会话数据和停机回退方式见 [C05 交付记录](docs/runs/2026-12-16-C05.md)。

### 从源码生成试用包

仓库仅发布源码和测试材料。详细评审记录、权重和构建产物保存在本地。使用 Python 3.12+，下载 [llama.cpp b4514 源码 tar.gz](https://github.com/ggml-org/llama.cpp/releases/tag/b4514)，在空的目标路径执行 `python scripts/prepare_c04_backend.py ARCHIVE build/deps`。将 ARCHIVE 换成下载文件。脚本先验证 SHA-256。

| 平台 | 含推理后端的构建 | 生成试用包和独立验收包 |
|---|---|---|
| Windows | `./scripts/build.ps1 -Test -LlamaSource build/deps/llama.cpp-b4514` | `python scripts/c05_package.py build/windows/stage build/tmp/c05-win windows build/windows` |
| Debian | `MW_LLAMA_SOURCE=build/deps/llama.cpp-b4514 bash scripts/build.sh --test` | `python3 scripts/c05_package.py build/debian/stage build/tmp/c05-linux linux build/debian` |

使用空的打包工作目录。默认试用组合使用 Qwen2.5-0.5B-Instruct Q4_K_M，需要 SSE4.2。Win7 SP1 x64 离线通过的虚拟机配置为 4 vCPU、2 GiB，单核出现过 120 秒超时。可选 Chat Completions、Responses 和 Messages 插件通过三端夹具验证，试用包不含外部连接与密钥。远程 TLS 需部署与目标 Qt、操作系统和运行库匹配的受支持后端，离线包不附带。

使用 `restore-profile` 将已校验内容原子发布到全新的应用数据目录 profiles/配置名。会话在 sessions，知识与记忆在 state，项目重绑时向 `mw_project bind-restored` 传入新目录下的 sessions。恢复不复制权限、密钥或自动任务，需重新选择可信启动组合。

## 构建目录保留规则

| 路径 | 保留内容 |
|---|---|
| build/windows、build/debian | 每个平台一套当前构建树、stage、最近报告、阶段最终包与在验包 |
| build/logs/卡号 | 验收命令、日志、失败样本和复验结果 |
| build/models、build/deps | 各保留一份当前已校验权重及可选本机后端源码 |
| build/archive | 原型、历史基线、摘要关联的验收包及设计交接历史 |
| build/tmp | 当前卡的解压、模拟服务和工作副本。验收结束先归档证据，再清理本卡副本 |

根目录只展示最新交接件。B 阶段原包存入 build/archive/B，C01–C03 存入 build/archive/C，C04 存入 build/archive/C04。历史脚本需要上一卡 ZIP 时，从归档复制对应文件到 build/windows，再执行打包。归档保留原文件名及摘要。

退出测试进程后运行 `./scripts/clean-build.ps1` 预览 C01 和 B 系列旧式解压目录，确认日志已归档后加 `-Apply` 清理。新验收优先使用临时目录并在退出时释放。每次交付前复查根目录和临时目录。
