using System;
using System.Collections.Generic;
using System.IO;
using MiaoWu.Core.Pets;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.Infrastructure.Pets
{
    /// <summary>
    /// 读取桌宠素材包（<c>pet\pet.json</c> + 若干雪碧图）。素材是随应用发布的静态资源，
    /// 不做热加载：解析失败只返回 null 并记一条日志，桌宠安静地不启动。
    /// </summary>
    public sealed class PetAssetLoader
    {
        public const string ManifestFileName = "pet.json";

        private readonly Action<string> _log;

        public PetAssetLoader(Action<string> log = null)
        {
            _log = log;
        }

        /// <summary>可执行文件旁边的 <c>pet</c> 目录；安装包与开发构建都是这个位置。</summary>
        public static string DefaultDirectory
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pet"); }
        }

        /// <summary>
        /// 从一个素材目录加载。返回 null 表示没有素材：目录不存在、manifest 损坏、
        /// 或者没有任何一条可用片段——桌宠应当因此不启动。
        /// </summary>
        public PetManifest Load(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return null;
            }

            string manifestPath = Path.Combine(directory, ManifestFileName);
            if (!File.Exists(manifestPath))
            {
                Log("桌宠素材缺失：" + manifestPath);
                return null;
            }

            JsonValue root;
            try
            {
                root = JsonParser.Parse(File.ReadAllText(manifestPath));
            }
            catch (Exception exception)
            {
                Log("桌宠 manifest 解析失败：" + exception.Message);
                return null;
            }

            if (root == null || root.Kind != JsonKind.Object)
            {
                Log("桌宠 manifest 不是对象。");
                return null;
            }

            var manifest = new PetManifest
            {
                Version = root.Get("version") == null ? 1 : root.Get("version").AsInt(1)
            };

            JsonValue canvas = root.Get("canvas");
            if (canvas != null && canvas.Kind == JsonKind.Object)
            {
                manifest.CanvasWidth = ReadInt(canvas, "width", 0);
                manifest.CanvasHeight = ReadInt(canvas, "height", 0);
                manifest.AnchorX = ReadDouble(canvas, "anchorX", double.NaN);
                manifest.AnchorY = ReadDouble(canvas, "anchorY", double.NaN);
            }

            JsonValue clips = root.Get("clips");
            if (clips != null && clips.Kind == JsonKind.Array)
            {
                foreach (JsonValue node in clips.Items)
                {
                    PetClip clip = ReadClip(node, directory, manifest);
                    if (clip != null)
                    {
                        manifest.Clips.Add(clip);
                    }
                }
            }

            manifest.Normalize();
            if (manifest.Clips.Count == 0 || manifest.FindBySlot(PetSlots.Idle) == null)
            {
                Log("桌宠素材里没有可用的待机片段。");
                return null;
            }

            return manifest;
        }

        private PetClip ReadClip(JsonValue node, string directory, PetManifest manifest)
        {
            if (node == null || node.Kind != JsonKind.Object)
            {
                return null;
            }

            string id = node.Get("id") == null ? null : node.Get("id").AsString();
            string sheet = node.Get("sheet") == null ? null : node.Get("sheet").AsString();
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(sheet))
            {
                return null;
            }

            string sheetPath = Path.Combine(directory, sheet);
            if (!File.Exists(sheetPath))
            {
                Log("桌宠片段缺少雪碧图：" + sheetPath);
                return null;
            }

            var clip = new PetClip
            {
                Id = id.Trim(),
                Slot = (node.Get("slot") == null ? null : node.Get("slot").AsString()) ?? id.Trim(),
                Label = (node.Get("label") == null ? null : node.Get("label").AsString()) ?? id,
                SheetPath = sheetPath,
                Fps = ReadDouble(node, "fps", 12),
                Frames = ReadInt(node, "frames", 0),
                Width = ReadInt(node, "width", manifest.CanvasWidth),
                Height = ReadInt(node, "height", manifest.CanvasHeight),
                AnchorX = ReadDouble(node, "anchorX", manifest.AnchorX),
                AnchorY = ReadDouble(node, "anchorY", manifest.AnchorY),
                Loop = node.Get("loop") != null && node.Get("loop").AsBoolean(false),
                HoldLast = node.Get("holdLast") == null || node.Get("holdLast").AsBoolean(true)
            };

            if (clip.Frames <= 0)
            {
                return null;
            }

            ReadMasks(node, clip);
            return clip;
        }

        /// <summary>
        /// 逐帧占用格：<c>grid: [columns, rows]</c> 加 <c>masks: ["base64", ...]</c>，
        /// 每个格子 1 bit、按行优先、低位在前。缺失时上层会退回整块画布。
        /// </summary>
        private static void ReadMasks(JsonValue node, PetClip clip)
        {
            JsonValue grid = node.Get("grid");
            JsonValue masks = node.Get("masks");
            if (grid == null || grid.Kind != JsonKind.Array || masks == null || masks.Kind != JsonKind.Array)
            {
                return;
            }

            int columns = grid.Get(0) == null ? 0 : grid.Get(0).AsInt(0);
            int rows = grid.Get(1) == null ? 0 : grid.Get(1).AsInt(0);
            if (columns <= 0 || rows <= 0 || columns * rows > 4096)
            {
                return;
            }

            int byteCount = (columns * rows + 7) / 8;
            int index = 0;
            foreach (JsonValue item in masks.Items)
            {
                if (index >= clip.Frames)
                {
                    break;
                }

                byte[] packed = null;
                if (item != null && item.Kind == JsonKind.String)
                {
                    try
                    {
                        packed = Convert.FromBase64String(item.AsString());
                    }
                    catch (FormatException)
                    {
                        packed = null;
                    }
                }

                if (packed == null || packed.Length < byteCount)
                {
                    clip.Masks.Add(null);
                }
                else
                {
                    var cells = new bool[columns * rows];
                    for (int bit = 0; bit < cells.Length; bit++)
                    {
                        cells[bit] = (packed[bit >> 3] & (1 << (bit & 7))) != 0;
                    }

                    clip.Masks.Add(new PetFrameMask(columns, rows, cells));
                }

                index++;
            }
        }

        private static int ReadInt(JsonValue node, string key, int fallback)
        {
            JsonValue value = node.Get(key);
            return value == null ? fallback : value.AsInt(fallback);
        }

        private static double ReadDouble(JsonValue node, string key, double fallback)
        {
            JsonValue value = node.Get(key);
            return value == null ? fallback : value.AsDouble(fallback);
        }

        private void Log(string message)
        {
            Action<string> log = _log;
            if (log != null)
            {
                log(message);
            }
        }
    }
}
