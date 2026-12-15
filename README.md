# 喵悟 MiaoWu

[首版 A 已通过三端工程验收](docs/runs/2026-12-15-A14-win7.md)。B 系列从[协作说明](docs/tasks/README.md)进入，当前卡见[进度](docs/STATUS.md)。

Qt Core 启动器支持 `--help`、`--version` 和 `--smoke-test`。直接启动在内核安装前报告诊断并返回 3。未知参数或多余参数返回 2。冒烟在 Qt Core 事件循环启动并退出后返回 0。

## 双工作区回声演示

验收构建完成后运行 Windows 的 build/windows/stage/MiaoWu.exe --demo，或 Debian 的 build/debian/stage/MiaoWu --demo。两个窗口分别属于 wsA 和 wsB。点击「打开回声演示」，输入文字并发送。关闭任一窗口会回收其桌面、页面和回声进程，另一个窗口可以继续使用。

演示使用编入内核的受信清单与锁。A13 已接入受信离线安装槽的选择、试运行和回退。维护命令与发布索引见 [恢复设计](docs/04-recovery.md)。

## 平台与构建

Windows 7 SP1 x64 为最低运行目标。A01–A07 已通过 [G0.1 三端兼容评审](docs/runs/2026-12-15-G0.1-review.md)，完整桌面与更新功能待后续验收。Windows 验收构建生成 build/windows/W04-win7-x64.zip。构建和部署要求见 [Windows 兼容方案](docs/09-windows.md)。

工程采用 C++17、Qt 5.15、CMake 3.24 或更高版本以及 Ninja。Windows 使用 Qt 5.15.2 和 MinGW GCC 8.1 x64。Debian 13 使用系统 g++ 和 Qt 5.15 开发包，另需 `xvfb-run` 执行验收。

| 平台 | 开发构建 | 构建并验收 |
|---|---|---|
| Windows PowerShell | `.\scripts\build.ps1` | `.\scripts\build.ps1 -Test` |
| Debian | `bash scripts/build.sh` | `bash scripts/build.sh --test` |

Windows 的 Qt 安装根目录默认是 `D:\Software\IDE\QT`，可用 `-QtRoot` 改为同结构的安装目录。开发构建产物位于 `build/windows/src/app` 和 `build/debian/src/app`。Windows 验收另在 `build/windows/stage` 暂存可执行文件及运行库，并用只含系统目录的 PATH 复验。验收使用临时隔离的用户和工作目录。

本地设计、任务和实施记录见 [项目进度](docs/STATUS.md)。
