"""Build desktop-pet sprite sheets from green-screen action clips.

The desktop pet plays pre-rendered clips, so every clip has to arrive as a
sprite sheet with a transparent background and a stable foot anchor.  The
source material is text-to-video output (Doubao / Jimeng): 1280x720, 24 fps,
a grey-green gradient backdrop, a bright ellipse "light patch" under the
subject, and a moving watermark.  None of that survives a naive key.

Pipeline per source file:

1. extract every native frame with ffmpeg (cached under ``.artifacts/pet``);
2. key the backdrop by **greenness** ``g = (G - max(R, B)) / 255`` - the
   backdrop is not ``#00FF00`` but its greenness is near constant across the
   gradient, while the character's is negative, so one soft threshold keys the
   whole gradient and the light patch with it;
3. **decontaminate** the semi-transparent edge: estimate the backdrop behind the
   subject from the alpha=0 pixels and un-mix ``C = a·Cs + (1-a)·B``, which turns
   the fur/backdrop blend (green spill, bright light-patch rim, 4:2:0 chroma
   bleed) back into plain fur colour;
4. **choke** the matte by one source pixel so the outermost ring is fully
   transparent and no backdrop colour can be composited there at all;
5. keep only the connected blob that contains the frame centre - this drops
   the watermark and any stray speck of backdrop that keyed as solid;
6. align the whole source to a shared anchor (median foot position for a
   standing clip, frame 0's feet for a clip that starts standing) so two clips
   cut from different videos do not jump when the pet switches between them;
7. downscale **premultiplied** (straight-alpha resampling pulls the bright
   backdrop RGB that transparent pixels still carry into the silhouette), pack
   the frames horizontally, and write ``pet.json`` next to the sheets.

The sheets are the bulk of the installer, so every sheet is written as an
8-bit palette PNG: 256 adaptive entries carry both colour and alpha (the pet is
a flat-shaded illustration, so 256 entries are visually lossless at 1x) and the
file comes out about six times smaller than the RGBA original.  Floyd-Steinberg
is *off* by default: dithering scatters the soft alpha ramp into isolated
speckles, which reads as a hairy/fuzzy rim on the desktop.

The canvas is *fixed* in ``sources.json`` rather than derived from the clips:
remote action packs are baked in a separate run and have to land on exactly the
same canvas and anchor as the base pack, otherwise a pack clip would sit a few
pixels off the ground.

Usage:
    python tools/pet/pet_pipeline.py probe          # geometry report only
    python tools/pet/pet_pipeline.py build          # write assets/pet/build
    python tools/pet/pet_pipeline.py build --preview  # + checkerboard previews
    python tools/pet/pet_pipeline.py pack          # build remote action packs
"""

from __future__ import annotations

import argparse
import base64
import gc
import hashlib
import json
import math
import os
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter

REPO_ROOT = Path(__file__).resolve().parents[2]
PET_ROOT = REPO_ROOT / "assets" / "pet"
BUILD_ROOT = PET_ROOT / "build"
PACK_BUILD_ROOT = PET_ROOT / "packs"
CACHE_ROOT = REPO_ROOT / ".artifacts" / "pet"
# 索引进仓库（几 KB）；包体也一起进仓库的 pets/packs/，索引按 raw 地址引用它们
# （GitHub raw 与码云 raw 同路径），不再依赖手工创建 pet-packs-v1 发行版。
INDEX_ROOT = REPO_ROOT / "pets"
PACK_PUBLIC_ROOT = INDEX_ROOT / "packs"
DEFAULT_BASE = "https://raw.githubusercontent.com/Twilightspark/MiaoWu/main/pets/packs"

# 水印、静帧与色键参数都在 sources.json 里；这里只放不随素材变化的常量。
ALPHA_THRESHOLD = 0.5      # 判定"实体像素"的 alpha 门槛（连通域种子用）
BBOX_THRESHOLD = 0.35      # 量 bbox 的门槛，比实体低一点以保住软边
FOOT_BAND = 8              # 脚底带高度（源像素），用来算锚点横坐标
DILATE = 4                 # 连通域外扩，保住被洪水填充切掉的软边

# 逐帧占用格：桌面宠物的命中测试用它，格子里实体像素超过 15% 才算"挡住点击"。
GRID_COLUMNS = 20
GRID_ROWS = 15
MASK_COVERAGE = 0.15

# 雪碧图落盘用 8 位调色板：256 个自适应槽位同时承载颜色与 alpha，
# 体积约为 RGBA 的 1/6，画面上看不出差别（猫是平涂插画，不是照片）。
PALETTE_COLORS = 256

# 逗猫棒光标：assets/toy.png 是 3×3 的九宫格设计稿，取左上角那根（蓝蝴蝶结 + 铃铛 + 羽毛）。
# 画布钉成 160×160，手柄末端（cap）固定在 (8,156)；应用按 (40,116) 的手柄中段握点摆放，
# 那是一个纯运行时常量，不需要再读一份配置。
TEASER_SOURCE = PET_ROOT.parent / "toy.png"
TEASER_SIZE = 160
TEASER_ART_HEIGHT = 140
TEASER_CAP = (8, 156)


# --------------------------------------------------------------------------
# shell helpers
# --------------------------------------------------------------------------


def run(cmd: list[str]) -> None:
    result = subprocess.run(cmd, capture_output=True, text=True)
    if result.returncode != 0:
        sys.stderr.write(" ".join(cmd) + "\n")
        sys.stderr.write(result.stderr or "")
        raise SystemExit("ffmpeg failed: " + str(result.returncode))


def probe_video(path: Path) -> dict:
    result = subprocess.run(
        [
            "ffprobe", "-v", "error",
            "-select_streams", "v:0",
            "-show_entries", "stream=width,height,r_frame_rate,nb_frames,duration",
            "-of", "json",
            str(path),
        ],
        capture_output=True,
        text=True,
    )
    if result.returncode != 0:
        raise SystemExit("ffprobe failed: " + (result.stderr or ""))
    stream = json.loads(result.stdout)["streams"][0]
    num, _, den = (stream.get("r_frame_rate") or "24/1").partition("/")
    fps = float(num) / float(den or 1)
    return {
        "width": int(stream["width"]),
        "height": int(stream["height"]),
        "fps": fps,
        "frames": int(stream.get("nb_frames") or 0),
        "duration": float(stream.get("duration") or 0.0),
    }


def extract_frames(source: Path, info: dict) -> list[Path]:
    """Extract every native frame once, cached by file name + mtime + size."""
    cache = CACHE_ROOT / source.stem / "native"
    stamp = cache / "stamp.txt"
    key = "%s|%d|%d|%s" % (source.name, source.stat().st_size,
                           int(source.stat().st_mtime), info["frames"])
    if cache.is_dir() and stamp.is_file() and stamp.read_text(encoding="utf-8") == key:
        frames = sorted(cache.glob("f_*.png"))
        if len(frames) == info["frames"]:
            return frames

    if cache.is_dir():
        shutil.rmtree(cache)
    cache.mkdir(parents=True, exist_ok=True)
    run([
        "ffmpeg", "-v", "error", "-y", "-i", str(source),
        "-vsync", "0", str(cache / "f_%04d.png"),
    ])
    frames = sorted(cache.glob("f_*.png"))
    stamp.write_text(key, encoding="utf-8")
    return frames


# --------------------------------------------------------------------------
# keying
# --------------------------------------------------------------------------


def backdrop_greenness(rgb: np.ndarray) -> float:
    """Median greenness of the frame border - the backdrop's own level."""
    r = rgb[:, :, 0].astype(np.float32)
    g = rgb[:, :, 1].astype(np.float32)
    b = rgb[:, :, 2].astype(np.float32)
    green = (g - np.maximum(r, b)) / 255.0
    band = 24
    border = np.concatenate([
        green[:band, :].ravel(),
        green[-band:, :].ravel(),
        green[:, :band].ravel(),
        green[:, -band:].ravel(),
    ])
    return float(np.median(border))


def smoothstep(edge0: float, edge1: float, x: np.ndarray) -> np.ndarray:
    t = np.clip((x - edge0) / max(edge1 - edge0, 1e-6), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def centre_blob_mask(mask: np.ndarray, centre: tuple[int, int] | None = None) -> np.ndarray:
    """Largest-resolution flood fill from the frame centre, run-length based.

    Pillow's ``ImageDraw.floodfill`` is unreliable on ``L`` images in Pillow 12,
    and a per-pixel BFS over 921k pixels is far too slow in Python.  Labelling
    runs of solid pixels and unioning vertically overlapping runs is both exact
    and fast.
    """
    height, width = mask.shape
    parent: list[int] = []
    runs: list[tuple[int, int, int]] = []          # (y, start, end)
    previous: list[tuple[int, int, int]] = []      # (start, end, runId)

    def find(index: int) -> int:
        while parent[index] != index:
            parent[index] = parent[parent[index]]
            index = parent[index]
        return index

    def union(a: int, b: int) -> None:
        ra, rb = find(a), find(b)
        if ra != rb:
            parent[rb] = ra

    for y in range(height):
        index = np.flatnonzero(mask[y])
        current: list[tuple[int, int, int]] = []
        if index.size:
            cuts = np.flatnonzero(np.diff(index) > 1)
            starts = np.concatenate(([index[0]], index[cuts + 1])).tolist()
            ends = np.concatenate((index[cuts], [index[-1]])).tolist()
            base = len(parent)
            for offset in range(len(starts)):
                parent.append(base + offset)
                runs.append((y, starts[offset], ends[offset]))
                current.append((starts[offset], ends[offset], base + offset))

        i = j = 0
        while i < len(previous) and j < len(current):
            p_start, p_end, p_id = previous[i]
            c_start, c_end, c_id = current[j]
            if p_start <= c_end and c_start <= p_end:
                union(c_id, p_id)
            if p_end < c_end:
                i += 1
            else:
                j += 1
        previous = current

    if not runs:
        return np.zeros_like(mask)

    # 种子：离种子点最近的实体像素所在的那一段。
    if centre is None:
        cy, cx = height // 2, width // 2
    else:
        cy, cx = int(centre[0]), int(centre[1])
        cy = min(max(cy, 0), height - 1)
        cx = min(max(cx, 0), width - 1)
    best = None
    for run_id, (y, start, end) in enumerate(runs):
        if start <= cx <= end:
            distance = abs(y - cy)
        else:
            distance = abs(y - cy) + min(abs(start - cx), abs(end - cx))
        if best is None or distance < best[0]:
            best = (distance, run_id)
        if distance == 0:
            break

    root = find(best[1])
    out = np.zeros_like(mask)
    for run_id, (y, start, end) in enumerate(runs):
        if find(run_id) == root:
            out[y, start:end + 1] = True
    return out


def keep_centre_blob(alpha: np.ndarray, settings: dict | None = None) -> np.ndarray:
    """Flood fill from the frame centre so the watermark and stray specks drop."""
    base = alpha > ALPHA_THRESHOLD
    kept = centre_blob_mask(base)

    # 头顶的表情符号（问号、爱心）和猫身不相连，会被连通域当成水印丢掉。
    # keepAbove 从头顶再往上找一次最近的连通块，只补这一块，不碰角落里的水印。
    above = int((settings or {}).get("keepAbove", 0))
    if above > 0:
        ys, xs = np.nonzero(kept)
        if len(ys):
            seed_y = max(0, int(ys.min()) - above)
            extra = centre_blob_mask(
                base, centre=(seed_y, int((xs.min() + xs.max()) / 2)))
            if extra.any():
                kept = kept | extra

    # 外扩几像素，把洪水填充之前被门槛切掉的软边补回来。
    # ``dilate`` 可按来源覆盖：有些视频在角色外缘画了一圈亮绿描边，
    # 外扩会把那圈重新放回轮廓里，这时要收小（0 表示不外扩）。
    dilate = max(0, int((settings or {}).get("dilate", DILATE)))
    if dilate <= 0:
        return alpha * kept.astype(np.float32)
    grown = np.asarray(
        Image.fromarray((kept * 255).astype(np.uint8), "L")
        .filter(ImageFilter.MaxFilter(dilate * 2 + 1))
    ) > 128
    return alpha * grown.astype(np.float32)


def fill_neighbour_colors(rgb: np.ndarray, known: np.ndarray,
                          target: np.ndarray, passes: int) -> np.ndarray:
    """把 ``target`` 区域的颜色从 ``known`` 区域一轮轮往外传。

    每轮用的是**已经填好的颜色**：只从原图取色的话，目标区外圈永远是
    「主体 + 背景」的混色，缩到 200px 之后就是那圈看得见的亮边。
    """
    work = rgb.copy()
    filled = known.copy()
    height, width = known.shape
    for _ in range(max(1, passes)):
        if filled.all() or not target.any():
            break
        pending = target & ~filled
        for dy in (-1, 0, 1):
            for dx in (-1, 0, 1):
                if dy == 0 and dx == 0:
                    continue
                ys = slice(max(dy, 0), height + min(dy, 0))
                yd = slice(max(-dy, 0), height + min(-dy, 0))
                xs = slice(max(dx, 0), width + min(dx, 0))
                xd = slice(max(-dx, 0), width + min(-dx, 0))
                take = filled[ys, xs] & pending[yd, xd]
                if not take.any():
                    continue
                view_rgb = work[yd, xd]
                view_fill = filled[yd, xd]
                view_rgb[take] = work[ys, xs][take]
                view_fill |= take
    return work


def bleed_edge(rgb: np.ndarray, alpha: np.ndarray, passes: int = 6,
               solid: float = 0.85, ceiling: float = 0.85) -> np.ndarray:
    """Replace fringe colour with the nearest solid colour inside the subject.

    A keyed edge pixel is a blend of fur and backdrop, so it always looks like a
    pale rim over a dark desktop.  Painting the fringe with the interior colour
    and keeping only its alpha removes the rim without eating the silhouette.

    填充必须逐轮把**已经填好的颜色**往外传：早先的版本每轮都从原始 ``rgb``
    取色，于是只有紧贴实体的一圈是干净的内侧颜色，再往外的渐变带仍然是
    「毛 + 背景」的混色 —— 缩小到 200px 之后就是那圈看得见的亮边。

    ``ceiling`` 之上只填到 ``solid`` 为止：开了去混色之后中段的颜色已经还原
    成毛色，不该再被内侧颜色抹平（那样会吃掉胡须和长毛的尖）。
    """
    known = alpha > max(solid, ceiling)
    if not known.any():
        return rgb

    fringe = (alpha > 0.02) & (alpha <= ceiling)
    out = rgb.copy()
    out[fringe] = fill_neighbour_colors(rgb, known, fringe, passes)[fringe]
    return out


def scrub_green_fringe(rgb: np.ndarray, alpha: np.ndarray,
                       threshold: int = 14, passes: int = 16,
                       drop: float = 1.0, min_green: int = 0) -> tuple[np.ndarray, np.ndarray]:
    """Repaint（或直接削掉）绿占优的像素：视频画在角色外缘的亮绿描边。

    Some sources draw a light green-yellow rim light around the character.  It
    is opaque, so alpha-based bleed never touches it, and after downscaling it
    reads as a fluorescent halo.  Real fur and the accessories are never
    green-dominant (cream/brown have R > G, the bow is blue), so any pixel with
    ``G >= R - 2`` and ``G - B > threshold`` is treated as fringe: its colour is
    repainted from the nearest solid interior pixel, and ``drop`` (0–1) can also
    fade its alpha so the rim disappears instead of becoming a beige halo.

    ``min_green`` 是亮度下限：角色的深色描边往往也带一点绿（G 略高于 R），
    但它比那圈亮绿光晕暗得多；把阈值抬到 100 以上就只洗光晕、不动黑边。
    """
    if threshold <= 0:
        return rgb, alpha

    r = rgb[:, :, 0]
    g = rgb[:, :, 1]
    b = rgb[:, :, 2]
    greenish = ((alpha > 0.05) & (g >= r - 2) & ((g - b) > threshold)
                & (g >= min_green))
    if not greenish.any():
        return rgb, alpha

    out = rgb
    known = (alpha > 0.5) & ~greenish
    if known.any():
        out = rgb.copy()
        out[greenish] = fill_neighbour_colors(rgb, known, greenish, passes)[greenish]

    if drop < 1.0:
        alpha = alpha * np.where(greenish, max(0.0, drop), 1.0)
    return out, alpha


def box_blur(plane: np.ndarray, radius: int) -> np.ndarray:
    """Separable box blur through an integral image (BCL/Pillow 都没有 F 模式滤波）。"""
    r = max(1, int(radius))
    padded = np.pad(plane, r + 1, mode="edge")
    integral = np.pad(padded.cumsum(0).cumsum(1), ((1, 0), (1, 0)))
    k = 2 * r + 1
    height, width = plane.shape
    return (integral[k:k + height, k:k + width] - integral[0:height, k:k + width]
            - integral[k:k + height, 0:width] + integral[0:height, 0:width]) / float(k * k)


def background_plate(rgb: np.ndarray, alpha: np.ndarray,
                     radius: int = 24, shrink: int = 8) -> np.ndarray:
    """Estimate the backdrop *behind* the subject by normalised convolution.

    背景是平滑的灰绿渐变（加一块亮椭圆光斑），所以只要把 alpha≈0 的像素加权
    模糊出去，就能拿到被主体挡住的那块背景颜色。缩小 8 倍再做，比全分辨率
    便宜 64 倍，对渐变没有精度问题。
    """
    background = alpha <= 0.02
    height, width = alpha.shape
    small_size = (max(8, width // shrink), max(8, height // shrink))
    small_rgb = np.asarray(
        Image.fromarray(rgb.clip(0, 255).astype(np.uint8), "RGB")
        .resize(small_size, Image.BOX)).astype(np.float32)
    small_mask = np.asarray(
        Image.fromarray((background * 255).astype(np.uint8), "L")
        .resize(small_size, Image.BOX)).astype(np.float32) / 255.0

    numerator = np.dstack([box_blur(small_rgb[:, :, c] * small_mask, radius)
                           for c in range(3)])
    denominator = box_blur(small_mask, radius)
    plate = numerator / np.maximum(denominator, 1e-3)[:, :, None]
    missing = denominator < 1e-3
    if missing.any():
        known = small_rgb[small_mask > 0.5]
        plate[missing] = (np.median(known, axis=0) if len(known)
                          else np.median(small_rgb.reshape(-1, 3), axis=0))
    return np.asarray(
        Image.fromarray(plate.clip(0, 255).astype(np.uint8), "RGB")
        .resize((width, height), Image.BILINEAR)).astype(np.float32)


def decontaminate(rgb: np.ndarray, alpha: np.ndarray, plate: np.ndarray,
                  floor: float = 0.35, strength: float = 1.0) -> np.ndarray:
    """Un-mix the backdrop out of semi-transparent edge pixels.

    抠像的 alpha 是覆盖率，边缘像素满足 ``C = a·Cs + (1 - a)·B``；把 B 减掉再
    除以 a 就还原出主体自己的颜色。这一步同时干掉绿溢色、光斑造成的亮边和
    视频 4:2:0 色度下采样渗进轮廓的那一圈，比单纯"往内取色"更接近真实毛色。
    """
    if strength <= 0:
        return rgb
    a = np.maximum(alpha, floor)[:, :, None]
    unmixed = np.clip((rgb - (1.0 - alpha[:, :, None]) * plate) / a, 0.0, 255.0)
    return rgb * (1.0 - strength) + unmixed * strength


def choke_alpha(alpha: np.ndarray, pixels: int) -> np.ndarray:
    """Erode the matte by whole source pixels ("matte choke").

    收缩之后，轮廓外侧那 1px 永远是纯透明的，背景色没有机会被合成出来 ——
    剩下的抗锯齿由最后那次缩小重采样负责，所以边缘不会变硬。
    """
    if pixels <= 0:
        return alpha
    shrunk = Image.fromarray((alpha * 255.0).astype(np.uint8), "L")
    shrunk = shrunk.filter(ImageFilter.MinFilter(pixels * 2 + 1))
    return np.asarray(shrunk).astype(np.float32) / 255.0


_KEY_MODELS: dict = {}


def alpha_cache_dir(path: Path, backend: str) -> Path:
    """模型 alpha 的磁盘缓存目录（与抽帧缓存同级，按模型名分开）。"""
    return path.parent.parent / ("alpha-" + backend)


def cached_model_alpha(path: Path, backend: str) -> np.ndarray | None:
    """读缓存；抽帧缓存换过（视频改了）就整目录作废。"""
    root = alpha_cache_dir(path, backend)
    stamp = root / "stamp.txt"
    native = path.parent / "stamp.txt"
    if not stamp.is_file() or not native.is_file():
        return None
    if stamp.read_text(encoding="utf-8") != native.read_text(encoding="utf-8"):
        return None
    tile = root / (path.stem + ".npy")
    if not tile.is_file():
        return None
    return np.load(str(tile)).astype(np.float32)


def store_model_alpha(path: Path, backend: str, alpha: np.ndarray) -> None:
    root = alpha_cache_dir(path, backend)
    native = path.parent / "stamp.txt"
    key = native.read_text(encoding="utf-8") if native.is_file() else ""
    if root.is_dir() and (not (root / "stamp.txt").is_file()
                          or (root / "stamp.txt").read_text(encoding="utf-8") != key):
        shutil.rmtree(root)
    root.mkdir(parents=True, exist_ok=True)
    np.save(str(root / (path.stem + ".npy")), alpha.astype(np.float16))
    (root / "stamp.txt").write_text(key, encoding="utf-8")


def lean_session_options():
    """内存紧的机器上把 onnxruntime 的 CPU arena 关掉。

    默认的内存池会按最大一次推理预留一大块，峰值能到实际用量的两倍；这台机器
    长期只剩几百 MB 可用，开着 arena 时 BiRefNet 的 1024² 推理会直接
    ``bad allocation``。关掉之后每轮重新分配（略慢一点），峰值得以下来；
    数值结果不变，缓存可以继续用。
    """
    import onnxruntime as ort
    options = ort.SessionOptions()
    options.enable_cpu_mem_arena = False
    options.enable_mem_pattern = False
    return options


def model_alpha(path: Path, rgb: np.ndarray, backend: str) -> np.ndarray:
    """用 rembg 的语义分割模型出 alpha（``key.backend``）。

    rembg / onnxruntime 是**烘焙机上的可选依赖**，不进应用运行时。模型第一次
    调用才加载并按名字缓存（birefnet-general-lite 约 220 MB，落在
    ``U2NET_HOME``，默认 ``用户目录\\.u2net``）。

    结果按帧写进 ``.artifacts/pet/<来源>/alpha-<模型>/``：BiRefNet 单帧要几秒，
    重新烘焙时同一批帧不该再推一遍；换模型或换视频会各自作废旧缓存。

    注意：模型只给 alpha，颜色仍是源帧的颜色 —— 绿幕的溢色、色度下采样渗色
    还要靠后面的去溢色 / 去混色处理，不要指望它顺手把颜色也洗干净。
    """
    cached = cached_model_alpha(path, backend)
    if cached is not None:
        return cached

    try:
        from rembg import new_session, remove
    except ImportError as error:      # pragma: no cover - 只在没装 rembg 的机器上
        raise SystemExit(
            "key.backend = %s 需要 rembg + onnxruntime（pip install rembg 后在"
            "同一解释器里跑）：%s" % (backend, error))

    session = _KEY_MODELS.get(backend)
    if session is None:
        session = new_session(backend, sess_opts=lean_session_options())
        _KEY_MODELS[backend] = session
    cut = remove(Image.fromarray(rgb.astype(np.uint8), "RGB"), session=session)
    alpha = np.asarray(cut, dtype=np.uint8)[:, :, 3].astype(np.float32) / 255.0
    store_model_alpha(path, backend, alpha)
    # BiRefNet 在 1024² 上做推理，连续跑几百帧不主动回收会撞到 bad allocation。
    gc.collect()
    return alpha


def key_frame(path: Path, settings: dict) -> tuple[np.ndarray, np.ndarray]:
    """Return (straight RGBA uint8, alpha float32) for one source frame.

    ``settings["backend"]`` 留空时走绿幕抠像（逐像素、确定、零依赖）；指定成
    ``birefnet-general-lite`` 这类 rembg 模型名时改用语义分割出 alpha，颜色
    仍由同一套去溢色 / 去混色 / 描边处理收尾。
    """
    rgb = np.asarray(Image.open(path).convert("RGB")).astype(np.float32)
    r, g, b = rgb[:, :, 0], rgb[:, :, 1], rgb[:, :, 2]

    backend = str(settings.get("backend", "")).strip()
    if backend:
        alpha = model_alpha(path, rgb, backend)
    else:
        green = (g - np.maximum(r, b)) / 255.0

        level = backdrop_greenness(rgb)
        lo = level * settings.get("low", 0.40)
        hi = level * settings.get("high", 0.90)
        alpha = 1.0 - smoothstep(lo, hi, green)
        alpha = np.clip(alpha, 0.0, 1.0)

    # 去溢色：把 G 超过 max(R,B) 的那部分按比例收回来。奶油白毛色本身
    # G < R，蓝色蝴蝶结是 B > G，都不会被这一步改动。
    despill = settings.get("despill", 0.88)
    excess = np.maximum(g - np.maximum(r, b), 0.0)
    g = g - excess * despill

    # 二次方压一下半透明带：光斑在爪边留下的亮边 alpha 落在 0.5~0.9，
    # 这一下把它们推到 0 附近，代价是软边略薄（用连通域外扩补回来）。
    # 模型给的 alpha 是它自己的软边，再压一次会把胡须和耳尖压没，所以跳过。
    if not backend:
        alpha = np.clip(np.power(alpha, settings.get("gamma", 2.0)), 0.0, 1.0)

    rgb = np.dstack([r, g, b])

    # 去背景混色：按「覆盖率」把背景从半透明像素里解出来，绿溢色、光斑亮边
    # 和色度下采样渗色都在这一步被还原成毛色本身。
    decontam = float(settings.get("decontam", 1.0))
    if decontam > 0:
        plate = background_plate(rgb, alpha)
        rgb = decontaminate(rgb, alpha, plate,
                            float(settings.get("decontamFloor", 0.35)), decontam)

    # 兜底：alpha 太低（解出来不可信）的那一圈换成最近的内侧颜色。开了去混色
    # 之后上游颜色已经是毛色，所以只洗最外面这一条尾巴，别把胡须抹平。
    ceiling = float(settings.get("bleedCeiling", 0.20 if decontam > 0 else 0.85))
    rgb = bleed_edge(rgb, alpha, int(settings.get("bleed", 8)), ceiling=ceiling)

    # 有的来源在角色外缘画了一圈亮绿描边（不透明，alpha 洗不掉）；按颜色把
    # 绿占优的像素从毛色重新涂一遍，否则缩到 200px 后是一圈荧光边。
    scrub = int(settings.get("scrubGreen", 0))
    if scrub > 0:
        rgb, alpha = scrub_green_fringe(
            rgb, alpha, scrub,
            drop=float(settings.get("scrubGreenDrop", 1.0)),
            min_green=int(settings.get("scrubGreenMin", 0)))

    # 收 1 个源像素的轮廓：外侧那圈已经不参与合成了，毛边没有落脚处。
    alpha = choke_alpha(alpha, int(settings.get("choke", 1)))

    alpha = keep_centre_blob(alpha, settings)

    # 有些来源的「脚下光斑」是暖黄绿色，绿度落在前景阈值里，会被当成实体连在爪子上；
    # groundFromY 以下只保留 R >= G 的像素（猫毛、爪子、尾巴），把 G > R 的光斑切掉。
    ground_from = int(settings.get("groundFromY", 0))
    if ground_from > 0:
        rows = np.arange(alpha.shape[0])[:, None]
        alpha = alpha * np.where((rows >= ground_from) & (g >= r), 0.0, 1.0)

    out = np.dstack([rgb[:, :, 0], rgb[:, :, 1], rgb[:, :, 2],
                     alpha * 255.0]).clip(0, 255).astype(np.uint8)
    return out, alpha


# --------------------------------------------------------------------------
# geometry
# --------------------------------------------------------------------------


def measure(rgba: np.ndarray) -> dict:
    alpha = rgba[:, :, 3].astype(np.float32) / 255.0
    ys, xs = np.nonzero(alpha > BBOX_THRESHOLD)
    if len(xs) == 0:
        return {"empty": True}
    y0, y1 = int(ys.min()), int(ys.max())
    x0, x1 = int(xs.min()), int(xs.max())
    band = alpha[max(y0, y1 - FOOT_BAND): y1 + 1, :] > 0.6
    bx = np.nonzero(band.any(axis=0))[0]
    foot_x = float(np.median(bx)) if len(bx) else (x0 + x1) / 2.0
    return {
        "empty": False,
        "x0": x0, "x1": x1, "y0": y0, "y1": y1,
        "width": x1 - x0 + 1, "height": y1 - y0 + 1,
        "foot_x": foot_x,
        "coverage": float((alpha > BBOX_THRESHOLD).mean()),
    }


def frame_mask(tile: Image.Image) -> str:
    """Coarse occupancy grid per frame, base64 of 1 bit per cell.

    The WPF window needs to know whether the cursor is over the cat so the rest
    of the sprite rectangle can pass clicks through to the desktop.  Reading the
    full-resolution alpha at runtime would cost a 300 KB copy per mouse move, so
    the pipeline bakes a 20x15 grid instead: 38 bytes per frame, ~16 px cells.
    """
    alpha = np.asarray(tile)[:, :, 3]
    height, width = alpha.shape
    cells = np.zeros((GRID_ROWS, GRID_COLUMNS), dtype=bool)
    for row in range(GRID_ROWS):
        y0 = row * height // GRID_ROWS
        y1 = max(y0 + 1, (row + 1) * height // GRID_ROWS)
        for column in range(GRID_COLUMNS):
            x0 = column * width // GRID_COLUMNS
            x1 = max(x0 + 1, (column + 1) * width // GRID_COLUMNS)
            cells[row, column] = (
                alpha[y0:y1, x0:x1] > 96).mean() > MASK_COVERAGE
    packed = np.packbits(cells.reshape(-1), bitorder="little")
    return base64.b64encode(packed.tobytes()).decode("ascii")


def resample(rgba: np.ndarray, scale: float) -> Image.Image:
    """Premultiplied downscale - straight-alpha resampling fringes the edges."""
    img = Image.fromarray(rgba, "RGBA")
    if abs(scale - 1.0) < 1e-4:
        return img
    w = max(1, int(round(rgba.shape[1] * scale)))
    h = max(1, int(round(rgba.shape[0] * scale)))
    return resize_premultiplied(img, (w, h))


def resize_premultiplied(img: Image.Image, size: tuple[int, int],
                         resample: Image.Resampling = Image.LANCZOS) -> Image.Image:
    """Resize in straight alpha *after* weighting colour by alpha.

    ``RGBa`` 是预乘模式，Pillow 的 ``resize`` 会自己按 alpha 加权，转回 RGBA
    时再除回去 —— 透明像素里残留的背景色因此不会渗进轮廓。这就是那条 1px
    亮边的最后一段来源：整张 plate 里 alpha=0 的位置仍然保留着亮背景的 RGB。
    """
    premultiplied = img.convert("RGBa").resize(size, resample)
    return premultiplied.convert("RGBA")


# --------------------------------------------------------------------------
# config
# --------------------------------------------------------------------------


def load_config() -> dict:
    path = PET_ROOT / "sources.json"
    if not path.is_file():
        raise SystemExit("missing " + str(path))
    return json.loads(path.read_text(encoding="utf-8"))


def fixed_canvas(config: dict) -> dict | None:
    """Canvas pinned in sources.json - shared by the base pack and every action pack."""
    node = config.get("canvas") or {}
    if not node.get("width") or not node.get("height"):
        return None
    return {
        "width": int(node["width"]),
        "height": int(node["height"]),
        "anchorX": float(node["anchorX"]),
        "anchorY": float(node["anchorY"]),
    }


def load_packs() -> list[dict]:
    """Remote action packs are described in assets/pet/packs.json."""
    path = PET_ROOT / "packs.json"
    if not path.is_file():
        return []
    data = json.loads(path.read_text(encoding="utf-8"))
    return data.get("packs", [])


def release_base() -> str:
    """索引里包体地址的前缀。默认指向仓库里的 pets/packs/（raw），
    需要临时改到别处（例如自建镜像）时写 assets/pet/packs.json 的 releaseBase。"""
    path = PET_ROOT / "packs.json"
    if path.is_file():
        data = json.loads(path.read_text(encoding="utf-8"))
        configured = data.get("releaseBase")
        if configured:
            return configured.rstrip("/")
    return DEFAULT_BASE


def frames_for_clip(source_info: dict, clip: dict) -> list[int]:
    """Native frame indices covered by [from, to) at the clip's fps."""
    native_fps = source_info["fps"]
    fps = float(clip.get("fps", 12))
    step = max(1, int(round(native_fps / fps)))
    start = int(round(float(clip.get("from", 0.0)) * native_fps))
    end = int(round(float(clip["to"]) * native_fps))
    end = min(end, source_info["frames"])
    indices = list(range(start, end, step))
    if clip.get("reverse"):
        indices.reverse()
    # drop 掉范围内多余的帧：让时长贴合 fps，而不是多给半帧
    return indices


# --------------------------------------------------------------------------
# commands
# --------------------------------------------------------------------------


def command_probe(config: dict) -> None:
    for source in config["sources"]:
        path = PET_ROOT / source["file"]
        info = probe_video(path)
        frames = extract_frames(path, info)
        print("%s  %dx%d  %.3f fps  %d frames  %.2fs"
              % (path.name, info["width"], info["height"], info["fps"],
                 len(frames), info["duration"]))

        settings = source.get("key", {})
        samples = [0, len(frames) // 4, len(frames) // 2, len(frames) - 1]
        foots = []
        for index in samples:
            rgba, _ = key_frame(frames[index], settings)
            m = measure(rgba)
            foots.append(m["foot_x"])
            print("  frame %3d  bbox x %4d..%4d  y %4d..%4d  %3dx%-3d  foot_x %.1f"
                  % (index, m["x0"], m["x1"], m["y0"], m["y1"],
                     m["width"], m["height"], m["foot_x"]))
        print("  backdrop greenness %.4f" % backdrop_greenness(
            np.asarray(Image.open(frames[0]).convert("RGB")).astype(np.float32)))
        print("  foot_x spread %.1f px" % (max(foots) - min(foots)))


def prepare_sources(config: dict) -> dict[str, dict]:
    """Probe every source, key its pivot frame and put it on a shared ruler.

    不同视频的机位会自己变（s1 的猫高 444px，s2a 是 508px），所以每个来源都要按
    自己的站姿高度缩回同一把尺子，否则切片段时角色会忽大忽小。

    找不到文件的来源整条跳过，不报错：W2..W6 这类新素材可以先把条目写进
    sources.json / packs.json，视频到位再跑一次就生效。
    """
    stand_height = float(config["canvas"]["standHeight"])
    sources: dict[str, dict] = {}
    reference = None
    for source in config["sources"]:
        path = PET_ROOT / source["file"]
        if not path.is_file():
            print("skip source %-11s (file not found)" % source["file"])
            continue

        info = probe_video(path)
        frames = extract_frames(path, info)
        settings = source.get("key", {})
        pivot_index = min(int(source.get("pivot", 0)), len(frames) - 1)
        m = measure(key_frame(frames[pivot_index], settings)[0])
        if m["empty"]:
            raise SystemExit("pivot frame of %s keys to nothing" % path.name)

        # 躺姿 / 悬空片段没有站姿可量，用 standFrom 指定同机位的来源，沿用它的站姿高度；
        # 否则蜷起来的猫会被当成「站姿只有 40% 高」，缩放后比站着还大。
        stand = float(m["height"])
        stand_from = source.get("standFrom")
        if stand_from:
            ref = sources.get(Path(stand_from).name)
            if ref is None:
                raise SystemExit(
                    "source %s: standFrom %s must appear earlier in sources"
                    % (path.name, stand_from))
            stand = ref["stand"]

        sources[path.name] = {
            "frames": frames,
            "info": info,
            "key": settings,
            "pivot": pivot_index,
            "pivot_x": m["foot_x"],
            "pivot_y": float(m["y1"]),
            "stand": stand,
            "k": 1.0,
        }
        if reference is None:
            reference = path.name
        print("source %-11s pivot %3d  foot (%.1f, %.1f)  stand %dpx%s  %dx%d"
              % (path.name, pivot_index, m["foot_x"], float(m["y1"]),
                 stand, " (from %s)" % stand_from if stand_from else "",
                 info["width"], info["height"]))

    if reference is None:
        raise SystemExit("no source video found under " + str(PET_ROOT))

    ref_height = sources[reference]["stand"]
    for entry in sources.values():
        entry["k"] = ref_height / entry["stand"]
        entry["scale"] = stand_height / ref_height * entry["k"]
    return sources


def source_entry(clip: dict, sources: dict[str, dict]) -> dict | None:
    """Clip -> source entry; None when the video is missing (clip is skipped)."""
    return sources.get(PET_ROOT.joinpath(clip["source"]).name)


def resolve_canvas(config: dict, clips: list[dict], sources: dict[str, dict]) -> dict:
    """Canvas + anchor, pinned in sources.json and verified against every clip.

    Pinned rather than derived: an action pack is baked in a separate run and has
    to land on the same canvas and anchor as the base pack. When a new clip needs
    more room the build fails with the numbers to paste into sources.json.
    """
    margin = int(config["canvas"].get("margin", 8))

    min_x = min_y = math.inf
    max_x = max_y = -math.inf
    for clip in clips:
        entry = source_entry(clip, sources)
        if entry is None:
            continue
        for index in frames_for_clip(entry["info"], clip)[::3]:
            m = measure(key_frame(entry["frames"][index], entry["key"])[0])
            if m["empty"]:
                continue
            s = entry["scale"]
            min_x = min(min_x, (m["x0"] - entry["pivot_x"]) * s)
            max_x = max(max_x, (m["x1"] - entry["pivot_x"]) * s)
            min_y = min(min_y, (m["y0"] - entry["pivot_y"]) * s)
            max_y = max(max_y, (m["y1"] - entry["pivot_y"]) * s)

    fixed = fixed_canvas(config)
    if fixed is not None:
        cw, ch, anchor_x, anchor_y = (fixed["width"], fixed["height"],
                                      fixed["anchorX"], fixed["anchorY"])
        fits = (anchor_x + min_x >= 0 and anchor_x + max_x <= cw
                and anchor_y + min_y >= 0 and anchor_y + max_y <= ch)
        print("canvas %dx%d (pinned)  anchor (%.2f, %.2f)  extents x %.0f..%.0f  y %.0f..%.0f"
              % (cw, ch, anchor_x, anchor_y, min_x, max_x, min_y, max_y))
        if not fits:
            raise SystemExit(
                "clips do not fit the pinned canvas - update sources.json canvas to "
                "width %d, height %d, anchorX %.2f, anchorY %.2f"
                % (int(math.ceil(max_x - min_x)) + 1 + 2 * margin,
                   int(math.ceil(max_y - min_y)) + 1 + 2 * margin,
                   margin - min_x, margin - min_y))
        return {"width": cw, "height": ch, "anchorX": anchor_x, "anchorY": anchor_y}

    cw = int(math.ceil(max_x - min_x)) + 1 + 2 * margin
    ch = int(math.ceil(max_y - min_y)) + 1 + 2 * margin
    cw += cw % 2
    ch += ch % 2
    print("canvas %dx%d (derived)  anchor (%.1f, %.1f)  extents x %.0f..%.0f  y %.0f..%.0f"
          % (cw, ch, margin - min_x, margin - min_y, min_x, max_x, min_y, max_y))
    print("  tip: pin it with \"canvas\": {\"width\": %d, \"height\": %d, "
          "\"anchorX\": %.2f, \"anchorY\": %.2f}" % (cw, ch, margin - min_x, margin - min_y))
    return {"width": cw, "height": ch,
            "anchorX": margin - min_x, "anchorY": margin - min_y}


def render_clip(clip: dict, sources: dict[str, dict], canvas: dict) -> dict | None:
    """Key every frame of one clip onto the canvas; None when its source is gone."""
    entry = source_entry(clip, sources)
    if entry is None:
        print("skip clip %-11s (source %s missing)" % (clip["id"], clip["source"]))
        return None

    cw, ch = canvas["width"], canvas["height"]
    anchor_x, anchor_y = canvas["anchorX"], canvas["anchorY"]
    indices = frames_for_clip(entry["info"], clip)

    left = entry["pivot_x"] + (0.0 - anchor_x) / entry["scale"]
    top = entry["pivot_y"] + (0.0 - anchor_y) / entry["scale"]
    src_w = max(1, int(round(cw / entry["scale"])))
    src_h = max(1, int(round(ch / entry["scale"])))

    tiles: list[Image.Image] = []
    masks: list[str] = []
    for index in indices:
        rgba, _ = key_frame(entry["frames"][index], entry["key"])
        plate = Image.new("RGBA", (src_w, src_h), (0, 0, 0, 0))
        plate.paste(Image.fromarray(rgba, "RGBA"),
                    (-int(round(left)), -int(round(top))))
        tile = resize_premultiplied(plate, (cw, ch))
        tiles.append(tile)
        masks.append(frame_mask(tile))

    # 边缘溢出检查：任何贴着画布边缘的实体像素都说明主体被切了。
    clipped = 0
    for tile_index, tile in enumerate(tiles):
        alpha = np.asarray(tile)[:, :, 3]
        if alpha.max() == 0:
            continue
        if (alpha[0, :] > 200).any() or (alpha[-1, :] > 200).any() \
                or (alpha[:, 0] > 200).any() or (alpha[:, -1] > 200).any():
            clipped += 1
            print("clip %-10s frame %3d touches the canvas edge"
                  % (clip["id"], indices[tile_index]))

    return {
        "clip": clip,
        "tiles": tiles,
        "masks": masks,
        "clipped": clipped,
        "manifest": {
            "id": clip["id"],
            "slot": clip.get("slot", clip["id"]),
            "label": clip.get("label", clip["id"]),
            "sheet": clip["id"] + ".png",
            "fps": float(clip.get("playFps", clip.get("fps", 12))),
            "frames": len(tiles),
            "width": cw,
            "height": ch,
            "anchorX": round(anchor_x, 2),
            "anchorY": round(anchor_y, 2),
            "loop": bool(clip.get("loop", False)),
            "holdLast": bool(clip.get("holdLast", not clip.get("loop", False))),
            "grid": [GRID_COLUMNS, GRID_ROWS],
            "masks": masks,
        },
    }


def save_sheet(tiles: list[Image.Image], path: Path, palette: int,
               dither: bool = False) -> int:
    """Pack the frames horizontally and write an 8-bit palette PNG.

    256 adaptive entries carry colour *and* alpha in one pass (``fastoctree``
    quantises all four channels), which keeps the soft keyed edge intact while
    cutting the file to roughly a sixth of the RGBA sheet.

    默认关掉 Floyd-Steinberg：抖动会把半透明边缘打散成一粒粒的孤立像素，
    在桌面上看就是"毛边/砂粒"。有 256 个槽位，平涂插画不抖也不会出色带。
    """
    cw = tiles[0].width
    ch = tiles[0].height
    sheet = Image.new("RGBA", (cw * len(tiles), ch), (0, 0, 0, 0))
    for i, tile in enumerate(tiles):
        sheet.paste(tile, (i * cw, 0))

    if palette and palette >= 8:
        sheet = sheet.quantize(colors=int(palette),
                               method=Image.FASTOCTREE,
                               dither=Image.FLOYDSTEINBERG if dither else Image.NONE)
    sheet.save(str(path), optimize=True)
    return path.stat().st_size


def command_build(config: dict, preview: bool, palette: int, dither: bool = False) -> None:
    if BUILD_ROOT.is_dir():
        shutil.rmtree(BUILD_ROOT)
    BUILD_ROOT.mkdir(parents=True, exist_ok=True)

    sources = prepare_sources(config)
    canvas = resolve_canvas(config, config["clips"], sources)
    cw, ch = canvas["width"], canvas["height"]

    manifest = {
        "version": 1,
        "canvas": {"width": cw, "height": ch,
                   "anchorX": round(canvas["anchorX"], 2),
                   "anchorY": round(canvas["anchorY"], 2)},
        "clips": [],
        "generatedBy": "tools/pet/pet_pipeline.py",
    }

    report = []
    worst = 0
    total = 0
    for clip in config["clips"]:
        rendered = render_clip(clip, sources, canvas)
        if rendered is None:
            continue

        tiles = rendered["tiles"]
        worst = max(worst, rendered["clipped"])
        sheet_name = rendered["manifest"]["sheet"]
        size = save_sheet(tiles, BUILD_ROOT / sheet_name, palette, dither)
        if palette and palette >= 8:
            rendered["manifest"]["palette"] = int(palette)
        manifest["clips"].append(rendered["manifest"])
        total += size
        report.append((clip["id"], len(tiles), sheet_name, size, rendered["clipped"]))

        if preview and tiles:
            command_preview(tiles, clip["id"])

    if worst:
        raise SystemExit(
            "subject is clipped by the canvas in %d frame(s)" % worst)

    (BUILD_ROOT / "pet.json").write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8")
    total += (BUILD_ROOT / "pet.json").stat().st_size

    bake_teaser()

    print()
    for clip_id, count, sheet_name, size, clipped in report:
        flag = "  EDGE-CLIPPED %d" % clipped if clipped else ""
        print("%-10s %3d frames  %-10s %6.1f KB%s"
              % (clip_id, count, sheet_name, size / 1024.0, flag))
    print("total %.1f MB (palette %s)"
          % (total / (1024.0 * 1024.0), palette if palette else "off"))


def command_pack(config: dict, preview: bool, palette: int, dither: bool = False) -> None:
    """Bake every pack in packs.json into a zip + refresh the published index.

    Pack clips land on the same pinned canvas as the base pack, so the app can
    merge them into the manifest at runtime without re-scaling anything.
    """
    canvas = fixed_canvas(config)
    if canvas is None:
        raise SystemExit("action packs need a pinned canvas in sources.json")

    packs = load_packs()
    if not packs:
        raise SystemExit("missing packs in " + str(PET_ROOT / "packs.json"))

    sources = prepare_sources(config)
    if PACK_BUILD_ROOT.is_dir():
        shutil.rmtree(PACK_BUILD_ROOT)
    PACK_BUILD_ROOT.mkdir(parents=True, exist_ok=True)

    # 用了语义分割抠像就把模型名记进 pack.json：换模型 / 换权重会改变 alpha，
    # 包体哈希跟着变，索引换版本时要能一眼看出是哪个模型烘的。
    backends = sorted({
        (source.get("key") or {}).get("backend", "").strip()
        for source in config["sources"]
        if ((source.get("key") or {}).get("backend") or "").strip()
    })
    if backends:
        print("key backend: %s\n" % ", ".join(backends))

    base = release_base()
    entries = []
    worst = 0
    for pack in packs:
        pack_id = pack["id"]
        version = int(pack.get("version", 1))
        out_dir = PACK_BUILD_ROOT / pack_id
        out_dir.mkdir(parents=True, exist_ok=True)

        clips = []
        for clip in pack.get("clips", []):
            rendered = render_clip(clip, sources, canvas)
            if rendered is None:
                continue
            worst = max(worst, rendered["clipped"])
            save_sheet(rendered["tiles"], out_dir / rendered["manifest"]["sheet"], palette, dither)
            rendered["manifest"]["palette"] = int(palette)
            clips.append(rendered["manifest"])
            if preview:
                command_preview(rendered["tiles"], pack_id + "-" + clip["id"])

        if not clips:
            print("pack %-12s skipped (no clip source available)" % pack_id)
            continue

        pack_manifest = {
            "id": pack_id,
            "title": pack.get("title", pack_id),
            "description": pack.get("description", ""),
            "version": version,
            "canvas": {"width": canvas["width"], "height": canvas["height"],
                       "anchorX": round(canvas["anchorX"], 2),
                       "anchorY": round(canvas["anchorY"], 2)},
            "clips": clips,
            "generatedBy": "tools/pet/pet_pipeline.py",
        }
        # 只记这个包真正用到的模型：别的包用绿幕抠像，不该跟着写一个无关的模型名。
        pack_sources = {clip.get("source") for clip in pack.get("clips", [])}
        pack_backends = sorted({
            ((source.get("key") or {}).get("backend") or "").strip()
            for source in config["sources"] if source["file"] in pack_sources
        } - {""})
        if pack_backends:
            pack_manifest["keyBackends"] = pack_backends
        (out_dir / "pack.json").write_text(
            json.dumps(pack_manifest, ensure_ascii=False, indent=2) + "\n",
            encoding="utf-8")

        archive_name = "pet-pack-%s-v%d.zip" % (pack_id, version)
        archive_path = PACK_BUILD_ROOT / archive_name
        with zipfile.ZipFile(str(archive_path), "w", zipfile.ZIP_DEFLATED) as bundle:
            for path in sorted(out_dir.iterdir()):
                # 固定条目时间戳：包体按内容寻址（索引里的 SHA-256），
                # 重新烘焙同一个包不能因为文件 mtime 变了就换一个哈希。
                entry = zipfile.ZipInfo(path.name, date_time=(1980, 1, 1, 0, 0, 0))
                entry.compress_type = zipfile.ZIP_DEFLATED
                entry.external_attr = 0o644 << 16
                bundle.writestr(entry, path.read_bytes())

        blob = archive_path.read_bytes()
        # 包体随仓库分发：索引里的每个 URL 都必须能在这份目录里找到同样的字节。
        PACK_PUBLIC_ROOT.mkdir(parents=True, exist_ok=True)
        (PACK_PUBLIC_ROOT / archive_name).write_bytes(blob)
        entries.append({
            "id": pack_id,
            "title": pack_manifest["title"],
            "description": pack_manifest["description"],
            "version": version,
            "clips": len(clips),
            "bytes": len(blob),
            "sha256": hashlib.sha256(blob).hexdigest(),
            "file": archive_name,
            "url": base + "/" + archive_name,
        })
        print("pack %-12s v%d  %d clips  %6.1f KB  %s"
              % (pack_id, version, len(clips), len(blob) / 1024.0, archive_name))

    if worst:
        raise SystemExit(
            "subject is clipped by the canvas in %d frame(s)" % worst)

    INDEX_ROOT.mkdir(parents=True, exist_ok=True)
    index = {
        "version": 1,
        "distribution": {"base": base},
        "packs": entries,
        "generatedBy": "tools/pet/pet_pipeline.py pack",
    }
    (INDEX_ROOT / "index.json").write_text(
        json.dumps(index, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print("\nindex written: %s (%d pack(s), %.1f KB)"
          % (INDEX_ROOT / "index.json", len(entries),
             (INDEX_ROOT / "index.json").stat().st_size / 1024.0))


def bake_teaser() -> None:
    """把 assets/toy.png 左上角的逗猫棒抠成光标图，手柄末端钉在固定位置。

    设计稿是白底九宫格；这里只洪水填充从四角连通的白色，羽毛内部的白色不受影响。
    输出固定 160×160，手柄末端 ``TEASER_CAP``；应用以手柄中段 (40,116) 为握点。
    """
    if not TEASER_SOURCE.is_file():
        print("teaser     skipped (missing %s)" % TEASER_SOURCE)
        return

    source = Image.open(TEASER_SOURCE).convert("RGB")
    cell = source.crop((0, 0, source.width // 3, source.height // 3)).copy()

    magic = (255, 0, 255)
    ImageDraw.floodfill(cell, (0, 0), magic, thresh=40)
    rgb = np.asarray(cell).astype(np.int16)
    dist = np.abs(rgb - np.array(magic)).sum(axis=2)

    alpha = np.full(dist.shape, 255, dtype=np.uint8)
    alpha[dist <= 8] = 0
    soft = (dist > 8) & (dist < 90)
    alpha[soft] = np.clip((dist[soft] - 8) * 255 // 82, 0, 255).astype(np.uint8)

    art = Image.fromarray(np.dstack([np.asarray(cell), alpha]), "RGBA")
    art = art.crop(art.getbbox())

    height = TEASER_ART_HEIGHT
    width = max(1, round(art.width * height / art.height))
    art = art.resize((width, height), Image.LANCZOS)

    solid = np.asarray(art)[:, :, 3] > 32
    left_band = solid[:, : max(8, width // 4)]
    rows = np.where(left_band.any(axis=1))[0]
    cap_y = int(rows.max()) if len(rows) else height - 1
    columns = np.where(solid[cap_y])[0]
    cap_x = int(columns.min()) if len(columns) else 0

    canvas = Image.new("RGBA", (TEASER_SIZE, TEASER_SIZE), (0, 0, 0, 0))
    canvas.paste(art, (TEASER_CAP[0] - cap_x, TEASER_CAP[1] - cap_y), art)
    canvas.save(BUILD_ROOT / "teaser.png", optimize=True)
    print("teaser     160x160  cap=%d,%d  %6.1f KB"
          % (TEASER_CAP[0], TEASER_CAP[1],
             (BUILD_ROOT / "teaser.png").stat().st_size / 1024.0))


def command_preview(tiles: list[Image.Image], clip_id: str) -> None:
    """Checkerboard composite so edge halos are visible on light and dark."""
    sample = [tiles[i] for i in sorted({0, len(tiles) // 3,
                                        (2 * len(tiles)) // 3, len(tiles) - 1})]
    w, h = sample[0].size
    board = Image.new("RGB", (w * len(sample), h), (255, 255, 255))
    draw = ImageDraw.Draw(board)
    cell = 8
    for y in range(0, h, cell):
        for x in range(0, w * len(sample), cell):
            if ((x // cell) + (y // cell)) % 2:
                draw.rectangle([x, y, x + cell - 1, y + cell - 1], fill=(204, 204, 204))
    for i, tile in enumerate(sample):
        board.paste(tile, (i * w, 0), tile)
    preview_root = CACHE_ROOT / "preview"
    preview_root.mkdir(parents=True, exist_ok=True)
    board.save(preview_root / (clip_id + "-preview.png"))


def command_alpha(config: dict, limit: int) -> None:
    """把 pack 用到的模型 alpha 逐帧算出来放进缓存。

    BiRefNet 在 1024² 上推理，一口气跑几百帧会撞到 onnxruntime 的
    ``bad allocation``，所以按 ``--limit`` 分批跑：每批一个新进程，内存从零开始，
    进度落在 ``alpha-<模型>`` 缓存里，中断了重跑接着来。
    """
    jobs: list[tuple[Path, dict]] = []
    seen: set = set()

    for source in config["sources"]:
        settings = source.get("key") or {}
        if not settings.get("backend"):
            continue
        path = PET_ROOT / source["file"]
        if not path.is_file():
            continue
        info = probe_video(path)
        frames = extract_frames(path, info)
        index = min(int(source.get("pivot", 0)), len(frames) - 1)
        frame = frames[index]
        if frame not in seen:
            seen.add(frame)
            jobs.append((frame, settings))

    packs = load_packs() or []
    info_by_file: dict[str, dict] = {}
    frames_by_file: dict[str, list[Path]] = {}
    for pack in packs:
        for clip in pack.get("clips", []):
            name = clip["source"]
            source = next((s for s in config["sources"] if s["file"] == name), None)
            if source is None or not (source.get("key") or {}).get("backend"):
                continue
            path = PET_ROOT / name
            if not path.is_file():
                continue
            if name not in info_by_file:
                info_by_file[name] = probe_video(path)
                frames_by_file[name] = extract_frames(path, info_by_file[name])
            for index in frames_for_clip(info_by_file[name], clip):
                frame = frames_by_file[name][index]
                if frame not in seen:
                    seen.add(frame)
                    jobs.append((frame, source.get("key") or {}))

    # 随包自带的动作（sources.json 的 clips）走同一个 build，也要一起预热。
    for clip in config.get("clips", []):
        name = clip["source"]
        source = next((s for s in config["sources"] if s["file"] == name), None)
        if source is None or not (source.get("key") or {}).get("backend"):
            continue
        path = PET_ROOT / name
        if not path.is_file():
            continue
        if name not in info_by_file:
            info_by_file[name] = probe_video(path)
            frames_by_file[name] = extract_frames(path, info_by_file[name])
        for index in frames_for_clip(info_by_file[name], clip):
            frame = frames_by_file[name][index]
            if frame not in seen:
                seen.add(frame)
                jobs.append((frame, source.get("key") or {}))

    pending = [job for job in jobs if cached_model_alpha(job[0], job[1]["backend"]) is None]
    print("alpha: %d frame(s) needed, %d cached, %d pending"
          % (len(jobs), len(jobs) - len(pending), len(pending)))
    if not pending:
        return

    batch = pending[:limit] if limit > 0 else pending
    for frame, settings in batch:
        rgb = np.asarray(Image.open(frame).convert("RGB")).astype(np.float32)
        model_alpha(frame, rgb, settings["backend"])
    print("alpha: %d done this run, %d left"
          % (len(batch), len(pending) - len(batch)))


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=["probe", "build", "pack", "alpha"])
    parser.add_argument("--preview", action="store_true")
    parser.add_argument("--limit", type=int, default=40,
                        help="alpha: frames to key per run (one process per batch)")
    parser.add_argument("--palette", type=int, default=PALETTE_COLORS,
                        help="palette colours per sheet (0 keeps 32-bit RGBA)")
    parser.add_argument("--dither", action="store_true",
                        help="Floyd-Steinberg the palette (default off: dithering "
                             "speckles the keyed edge)")
    args = parser.parse_args()

    os.chdir(REPO_ROOT)
    config = load_config()
    if args.command == "probe":
        command_probe(config)
    elif args.command == "alpha":
        command_alpha(config, args.limit)
    elif args.command == "pack":
        command_pack(config, args.preview, args.palette, args.dither)
    else:
        command_build(config, args.preview, args.palette, args.dither)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
