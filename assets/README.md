# assets 资源说明

来源：`D:\AI\MiaoWu`（.NET 原版，HEAD `c63e6e3`，0.13.0 beta），迁移日期 2026-12-14。
迁移原则：只搬「应用可直接消费」的资源；构建中间产物、生成用视频、截图与文档图不入库。

## 目录

```text
assets/
├─ MiaoWu.ico              应用图标（与原版 src/MiaoWu.App/Assets/Branding/MiaoWu.ico 逐字节相同）
├─ MiaoWu.png              标题栏/窗口图标（= 原版 assets/main.png，哈希相同）
├─ brand.qrc               Qt 资源：当前只嵌入 MiaoWu.png
├─ windows.rc              Windows 可执行文件图标
├─ brand/                  品牌插画（原版代码未引用，属素材）
│  ├─ pet.png              宠物主视觉
│  └─ toy.png              玩具/道具插画
├─ icons/
│  ├─ README.md            原版图标规范（viewBox 1024、纯 path、单色 fill）
│  ├─ svg/                 49 个 UI 图标源文件（kebab-case，含窗口控制、文件树、对话、设置等）
│  └─ brand/               9 个 brand_mark 变体 PNG
└─ pet/
   ├─ build/               基础宠物包：pet.json + 9 张精灵图（idle/work/drag/react/think/done/error/work-wait/work-sort）
   ├─ packs/
   │  ├─ idle-extra/       pack.json + idle-tail.png
   │  ├─ react/            pack.json + 6 张
   │  ├─ sleep/            pack.json + 3 张
   │  ├─ teaser/           pack.json + 5 张
   │  └─ *.zip             4 个分发归档（与原版 pets/packs 下的同名文件哈希一致）
   ├─ index.json           动作包分发索引（id/version/sha256/url，对应 C++ `PetPackIndex` 的 `packs` 数组）
   ├─ packs.json           动作包构建规格（clip 时间轴；`source` 指向未迁入的 mp4）
   └─ sources.json         基础包 clip/prompt 规格
```

合计 102 个文件（含本说明）、约 20.9 MB。

## 对应关系

| 参考目录 | 当前目录 | 说明 |
|---|---|---|
| `assets/svg/*.svg` | `assets/icons/svg/` | UI 图标源；原版由 `scripts/convert-svg-icons.py` 生成 `Themes/Icons.xaml`，C++ 侧后续按 C1 直接读 SVG |
| `assets/svg/brand_mark_*.png` | `assets/icons/brand/` | 品牌标记变体 |
| `assets/icons/README.md` | `assets/icons/README.md` | 图标绘制规范 |
| `assets/pet.png`、`assets/toy.png` | `assets/brand/` | 品牌插画 |
| `assets/pet/build/*` | `assets/pet/build/` | C++ `pet_asset` 直接可读：目录内 `pet.json` + 精灵图 |
| `assets/pet/packs/<id>/*` | `assets/pet/packs/<id>/` | C++ `pet_asset` 的远程动作包格式：`pack.json` + 精灵图 |
| `assets/pet/packs/*.zip` | `assets/pet/packs/` | 分发包归档，安装/校验用 |
| `pets/index.json` | `assets/pet/index.json` | 分发索引，含 sha256 |
| `assets/pet/packs.json`、`sources.json` | `assets/pet/` | 构建规格，留作追溯 |

## 未迁入

| 项 | 原因 |
|---|---|
| `assets/pet/*.mp4`（27 个，约 24.4 MB） | 动作包的生成源视频，应用运行时不需要；需要重建 pack 时再从原版取 |
| `assets/pet-prompts-all.txt` | 生成提示词文本，非运行资源 |
| `assets/main.png` | 与 `assets/MiaoWu.png` 哈希相同，不重复存放 |
| `src/MiaoWu.App/Assets/Branding/MiaoWu.ico` | 与 `assets/MiaoWu.ico` 哈希相同 |
| `pets/packs/*.zip` | 与 `assets/pet/packs/*.zip` 哈希相同，只保留一份 |
| `.artifacts/pet/**`、`.artifacts/ui/**` | 构建中间帧、接触表与界面截图，不是交付资源 |
| `docs/**` 图片 | 文档资料，已在 `docs/ui/` 与归档包中 |

## 使用约定

1. **宠物**：`assets/pet/build` 是基础宠物目录，直接把该目录传给 `PetAssetLoader`；`assets/pet/packs/<id>` 是可选动作包目录，传给 pack 加载器。zip 只用于安装/校验，不参与日常加载。
2. **图标**：`assets/icons/svg` 是唯一图标源，不要手工改 XML 后再改 XAML 那套流程；C++ 侧在 C1 建立 `ui/theme` 时按需挑选，未选中的不要打进 `brand.qrc`。
3. **品牌图**：`brand/` 只用于关于页、引导页和安装器；`MiaoWu.png` 保持被 `brand.qrc` 以 `:/MiaoWu.png` 引用，改名会破坏 `main.cpp`、`ui/window.cpp`。
4. **打包**：`brand.qrc` 目前只嵌 `MiaoWu.png`；宠物与图标按文件加载，部署时需要把 `assets/pet`、`assets/icons` 复制到可执行文件旁（构建脚本尚未自动复制，接线时补）。
5. **改动**：新增/替换资源时同步更新本文件的目录表；宠物包必须保持 `pack.json` 的 id 与目录名一致，否则加载器按 `PackInvalidId` 拒绝。
