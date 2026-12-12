using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Infrastructure;
using MiaoWu.Infrastructure.Tools;
using Xunit;

namespace MiaoWu.Tests.Tools
{
    /// <summary>
    /// read_image：把工作区图片读成 ToolImage（缓存路径 / 哈希 / 尺寸），
    /// 覆盖格式识别、自动缩放、透传、缓存去重与失败分类。
    /// </summary>
    public sealed class ReadImageToolTests : IDisposable
    {
        private readonly string _root;
        private readonly string _workspace;
        private readonly AppPaths _paths;
        private readonly ToolContext _context;
        private readonly ReadImageTool _tool;

        public ReadImageToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "miaowu-image-" + Guid.NewGuid().ToString("N"));
            _workspace = Path.Combine(_root, "workspace");
            Directory.CreateDirectory(_workspace);

            _paths = new AppPaths(Path.Combine(_root, "appdata"));
            _paths.EnsureCreated();

            _tool = new ReadImageTool(_paths);
            _context = new ToolContext
            {
                SessionId = "s1",
                WorkspaceId = "w1",
                WorkspaceRoot = _workspace,
                Sandbox = new WorkspacePathSandbox(_workspace, FileSystemPathProbe.Instance),
                CallId = "call-1",
                Now = DateTimeOffset.UtcNow
            };
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, true);
                }
            }
            catch (IOException)
            {
            }
        }

        [Fact]
        public void ReadsSmallPngAndPassesItThroughUnchanged()
        {
            string path = CreatePng("shot.png", 320, 200, false);
            byte[] original = File.ReadAllBytes(path);

            ToolResult result = Run("{\"path\":\"shot.png\"}");

            Assert.True(result.IsSuccess, result.Content);
            Assert.Contains("320×200", result.Content);
            Assert.NotNull(result.Images);
            Assert.Single(result.Images);

            ToolImage image = result.Images[0];
            Assert.Equal("image/png", image.MimeType);
            Assert.Equal(320, image.Width);
            Assert.Equal(200, image.Height);
            Assert.Equal("shot.png", image.Caption);
            Assert.StartsWith("image:", image.GroupKey);
            Assert.True(File.Exists(image.CachePath));

            // 小图不需要重新编码：缓存里就是原字节。
            Assert.Equal(original, File.ReadAllBytes(image.CachePath));
            Assert.Equal(Sha256(original), image.Sha256);
        }

        [Fact]
        public void DownscalesLargeImagesToLongEdgeBudget()
        {
            CreatePng("big.png", 2400, 1200, false);

            ToolResult result = Run("{\"path\":\"big.png\"}");

            Assert.True(result.IsSuccess, result.Content);
            ToolImage image = result.Images[0];
            Assert.Equal(1568, image.Width);
            Assert.Equal(784, image.Height);
            Assert.Equal("image/jpeg", image.MimeType);
            Assert.Contains("2400×1200 → 1568×784", result.Content);
            Assert.True(new FileInfo(image.CachePath).Length <= 2560 * 1024);
        }

        [Fact]
        public void KeepsTransparencyWhenDownscalingPng()
        {
            CreatePng("alpha.png", 2000, 1000, true);

            ToolResult result = Run("{\"path\":\"alpha.png\"}");

            Assert.True(result.IsSuccess, result.Content);
            ToolImage image = result.Images[0];
            Assert.Equal(1568, image.Width);
            Assert.Equal("image/png", image.MimeType);
        }

        [Fact]
        public void IdentifiesExtensionlessImagesBySignature()
        {
            string path = CreatePng("picture", 160, 120, false);
            Assert.False(string.IsNullOrEmpty(path));

            ToolResult result = Run("{\"path\":\"picture\"}");

            Assert.True(result.IsSuccess, result.Content);
            Assert.Equal("image/png", result.Images[0].MimeType);
            Assert.EndsWith(".png", result.Images[0].CachePath);
        }

        [Fact]
        public void ReusesCacheForTheSameImage()
        {
            CreatePng("same.png", 200, 100, false);

            ToolResult first = Run("{\"path\":\"same.png\"}");
            ToolResult second = Run("{\"path\":\"./same.png\"}");

            Assert.True(first.IsSuccess, first.Content);
            Assert.True(second.IsSuccess, second.Content);
            Assert.Equal(first.Images[0].CachePath, second.Images[0].CachePath);
            Assert.Equal(first.Images[0].GroupKey, second.Images[0].GroupKey);
            Assert.Single(Directory.GetFiles(Path.Combine(_paths.CacheDirectory, "images")));
        }

        [Fact]
        public void RejectsImagesWhenTheModelCannotSee()
        {
            CreatePng("shot.png", 100, 100, false);
            _context.ModelSupportsImages = () => false;

            ToolResult result = Run("{\"path\":\"shot.png\"}");

            Assert.False(result.IsSuccess);
            Assert.Equal("image_unsupported_model", result.ErrorCode);
            Assert.Null(result.Images);
        }

        [Fact]
        public void RejectsUnsupportedExtensionBeforeDecoding()
        {
            File.WriteAllBytes(Path.Combine(_workspace, "vector.svg"), Encoding.UTF8.GetBytes("<svg/>"));

            ToolResult result = Run("{\"path\":\"vector.svg\"}");

            Assert.False(result.IsSuccess);
            Assert.Equal("image_unsupported_format", result.ErrorCode);
        }

        [Fact]
        public void RejectsCorruptImageContent()
        {
            File.WriteAllBytes(Path.Combine(_workspace, "broken.png"), Encoding.UTF8.GetBytes("not an image"));

            ToolResult result = Run("{\"path\":\"broken.png\"}");

            Assert.False(result.IsSuccess);
            Assert.Equal("image_decode_failed", result.ErrorCode);
        }

        [Fact]
        public void RejectsOversizedInput()
        {
            string path = Path.Combine(_workspace, "huge.png");
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                stream.SetLength(25L * 1024 * 1024);
            }

            ToolResult result = Run("{\"path\":\"huge.png\"}");

            Assert.False(result.IsSuccess);
            Assert.Equal("image_too_large", result.ErrorCode);
        }

        [Fact]
        public void RejectsMissingAndOutsidePaths()
        {
            ToolResult missing = Run("{\"path\":\"missing.png\"}");
            Assert.False(missing.IsSuccess);
            Assert.Equal("not_found", missing.ErrorCode);

            ToolResult outside = Run("{\"path\":\"..\\\\outside.png\"}");
            Assert.False(outside.IsSuccess);
            Assert.Equal("path_outside_workspace", outside.ErrorCode);
        }

        [Fact]
        public void RejectsTextFilesEvenWhenTheyAreNotImages()
        {
            File.WriteAllText(Path.Combine(_workspace, "notes.png"), "hello", new UTF8Encoding(false));

            ToolResult result = Run("{\"path\":\"notes.png\"}");

            Assert.False(result.IsSuccess);
            Assert.Equal("image_decode_failed", result.ErrorCode);
        }

        [Fact]
        public void DoesNotRequireApprovalAndStaysReadOnly()
        {
            Assert.False(_tool.RequiresApproval);
            Assert.Equal(ToolRisk.Low, _tool.Risk);
            Assert.Null(_tool.Describe(
                new ToolCall { Id = "c", Name = ToolNames.ReadImage, ArgumentsJson = "{\"path\":\"a.png\"}" },
                _context));
        }

        private ToolResult Run(string argumentsJson)
        {
            return _tool.ExecuteAsync(
                new ToolCall
                {
                    Id = "call-1",
                    Name = ToolNames.ReadImage,
                    ArgumentsJson = argumentsJson
                },
                _context,
                CancellationToken.None).GetAwaiter().GetResult();
        }

        private string CreatePng(string name, int width, int height, bool alpha)
        {
            string path = Path.Combine(_workspace, name);
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using (var bitmap = new Bitmap(
                width,
                height,
                alpha ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb))
            {
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    graphics.Clear(alpha ? Color.Transparent : Color.CornflowerBlue);
                    using (var brush = new SolidBrush(Color.OrangeRed))
                    {
                        graphics.FillEllipse(
                            brush,
                            width / 4,
                            height / 4,
                            Math.Max(1, width / 2),
                            Math.Max(1, height / 2));
                    }
                }

                bitmap.Save(path, ImageFormat.Png);
            }

            return path;
        }

        private static string Sha256(byte[] bytes)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                var builder = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    builder.Append(hash[i].ToString("x2"));
                }

                return builder.ToString();
            }
        }
    }
}
