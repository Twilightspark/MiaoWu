# UI 图标源

- 来源：`D:\AI\MiaoWu\assets\svg`（原版 0.13.0 beta），2026-12-14 迁入 `assets/icons/svg`。
- 原版用途：由 `scripts/convert-svg-icons.py` 抽取 `<path>` 生成 `src/MiaoWu.App/Themes/Icons.xaml`，WPF 用 `Path` + 动态画刷着色。该脚本与 XAML 不适用于 Qt，未迁入。
- 当前用途：C++ 侧图标唯一源；C1 阶段由 `ui/theme` 读取并着色。

## 规格

- 画布 `viewBox="0 0 1024 1024"`，只有纯 `<path>`，单色 `fill`，不使用 `stroke`。
- 不包含渐变、滤镜、`<text>`、`<image>`、`<style>`、`mask`、`clip-path`、动画。
- 文件名英文小写 kebab-case，按语义命名（`diff.svg` 必须是 diff）。
- 现有 49 个文件；`fill` 保留原色（`#000000` 或 `#666666`），**不是**主题色。

## Qt 侧约定

1. 不要把 SVG 直接当彩色 `QIcon` 用：颜色写死在 `fill` 里，切换主题不会变。
2. 推荐做法：用 `QXmlStreamReader` 取出 `path@d`，构造 `QPainterPath`，按当前 palette 的 foreground 填色并缓存成多尺寸 `QPixmap`；这也是原版 XAML 的做法。
3. 只有确实需要原色时才按文件加载；需要高 DPI 时按 16/20/24/32 生成 devicePixelRatio 对应的位图。
4. 未选中的图标不要打进 `brand.qrc`；`brand.qrc` 目前只嵌 `MiaoWu.png`。

## 新增图标

1. 放入 `assets/icons/svg/`，遵守上面的规格；不要改已有文件名（会破坏引用）。
2. 同步更新本文件与 `assets/README.md` 的数量。
3. 品牌标记变体放 `assets/icons/brand/`，与 UI 图标分开。
