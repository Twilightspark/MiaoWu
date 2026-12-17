# 喵悟 MiaoWu

[首版 A 已通过三端工程验收](docs/runs/2026-12-15-A14-win7.md)。[B 阶段逐卡通过](docs/runs/2026-12-16-B-stage.md)。[产品目标](docs/12-product-vision.md) · [插件架构](docs/13-plugin-architecture.md) · [最小聊天设计](docs/11-local-agent.md) · [进度](docs/STATUS.md)。

Qt Core 启动器支持 `--help`、`--version` 和 `--smoke-test`。直接启动在内核安装前报告诊断并返回 3。未知参数或多余参数返回 2。冒烟在 Qt Core 事件循环启动并退出后返回 0。

## D、E 集成版

当前可选组合覆盖离线帮助、会话搜索、受限文本查看、直连助手、自定义模型配置和按项目隔离的会话。D-M1 与 E-M1 的产品验收待完成。三端连续升级回退、正式桌面项目和分支入口、按模型窗口压缩、供应商缓存命中、知识问答与撤权联动、恢复后在应用内续聊仍需联合验证。

| 入口 | 用法 |
|---|---|
| 能力管理 | 运行 `mw_ui_capabilities`，选择解压后的候选目录，输入配置名和已核对的 candidate.json SHA-256。C05、D01–D03、D05 聊天使用 `c05-trial`，独立查看使用 `d04-viewer`，自定义模型使用 `d-model` |
| 离线扩展 | 从干净的 C05 试用目录分别运行 `scripts/d01_skill_package.py` 或 `scripts/d02_search_package.py`。D05 直连助手基于 D01，D03 查看器基于 D02。运行脚本时加 `--help` 查看参数。装配完成后再把已验证的外部 GGUF 放入需要它的候选目录 |
| 模型配置 | 用 `python scripts/d_provider_presets.py list` 查看预设。仅 OpenCode Go 已有真实联调记录。自定义连接由 `scripts/d_model_package.py` 显示配置指纹，再以 `--approve` 装配。凭据通过命名环境变量提供 |
| 项目会话 | `scripts/e01_project_package.py` 接受目录或项目 ID，支持 `--session` 与可选的 `--context-binaries`。自动摘录保留早期和近期用户原文片段以及日志序号 |
| 离线维护 | 关闭工作区后，用 `mw_session_maintenance` 列出会话、建立分支和操作快照。用 `mw_knowledge`、`mw_memory` 管理带修订号的本地资料 |

备份 v2 校验整份清单和逐文件摘要。旧版 v1 试验包需从原库重新导出。导出时提供最后一个参数可一并保存对应范围的知识和记忆。以下命令中的路径使用绝对路径，恢复目标需为新目录。

```text
mw_session_backup export user personal STORAGE OUTPUT STATE
mw_session_backup restore user personal OUTPUT NEW_STORAGE
mw_session_backup export project PROJECT_ID STORAGE PROJECT_OUTPUT STATE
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

使用空的打包工作目录。默认试用组合使用 Qwen2.5-0.5B-Instruct Q4_K_M，需要 SSE4.2。Win7 SP1 x64 离线通过的虚拟机配置为 4 vCPU、2 GiB，单核出现过 120 秒超时。可选 Chat Completions、Responses 和 Messages 插件通过三端夹具验证，试用包不含外部连接与密钥。仅 OpenCode Go 的 Chat Completions 路线做过真实服务联调。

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
