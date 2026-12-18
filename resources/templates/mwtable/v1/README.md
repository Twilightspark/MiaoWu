# 只读 MWTable 示例

先用发行清单核对源码包。在空构建目录运行以下命令，传入经核对的公开源码目录。

`cmake -S . -B build-preview -G Ninja -DMW_PUBLIC_SOURCE=/path/to/release/source`

`cmake --build build-preview --target mwtable_preview`

运行 `mwtable_preview --inspect-stdin`，由受信入口将选定的测试资料送入标准输入，可得到 JSON 表格模型。`--view-stdin` 用同一份资料打开只读表格。应用集成通过 MW/2 `format.mwtable.preview@1`，请求携带已选副本的 Base64 和 SHA-256。

首行是表头，字段以制表符分隔。显示前 20 行并报告余量。空字段与形似公式的内容按文本展示。超限、错误编码、错误摘要和未知调用方会返回错误。

查看用户已选择的 .mwtable 时启用。只问格式含义时给出说明。缺目标时由用户选择文件。撤下时移除声明与查看器，保留用户文件及其他处理器。
