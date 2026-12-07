using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using MiaoWu.Infrastructure.Updates;
using Xunit;

namespace MiaoWu.Tests.Updates
{
    /// <summary>
    /// 安装包断点续传的判定：只有同一个下载地址、且没超过资产大小的半截文件才能接着下；
    /// 换源（GitHub ↔ 码云）必须从头来，否则会把两个源的字节拼成坏包。总长优先取
    /// <c>Content-Range</c>，其次 <c>Content-Length</c> 加已有偏移。
    /// </summary>
    public sealed class UpdateResumeTests
    {
        private const string GitHubUrl =
            "https://github.com/Twilightspark/MiaoWu/releases/download/v0.11.7/MiaoWu-0.11.7-setup.exe";

        private const string GiteeUrl =
            "https://gitee.com/bloodreed/MiaoWu/releases/download/v0.11.7/MiaoWu-0.11.7-setup.exe";

        [Fact]
        public void ResumesWhenThePartialComesFromTheSameSource()
        {
            WithTempFiles((temp, source) =>
            {
                File.WriteAllBytes(temp, new byte[300]);
                UpdateResume.RememberSource(source, GitHubUrl);

                Assert.Equal(300, UpdateResume.ReadOffset(temp, source, GitHubUrl, 1000));
                // 来源比对忽略大小写与首尾空白。
                Assert.Equal(300, UpdateResume.ReadOffset(temp, source, "  " + GitHubUrl.ToUpperInvariant() + " ", 1000));
            });
        }

        [Fact]
        public void DoesNotResumeAcrossDownloadSources()
        {
            WithTempFiles((temp, source) =>
            {
                File.WriteAllBytes(temp, new byte[300]);
                UpdateResume.RememberSource(source, GitHubUrl);

                Assert.Equal(0, UpdateResume.ReadOffset(temp, source, GiteeUrl, 1000));
            });
        }

        [Fact]
        public void DiscardsBrokenOrOversizedPartials()
        {
            WithTempFiles((temp, source) =>
            {
                // 断点比资产还大：内容已经不是这个包了。
                File.WriteAllBytes(temp, new byte[1200]);
                UpdateResume.RememberSource(source, GitHubUrl);
                Assert.Equal(0, UpdateResume.ReadOffset(temp, source, GitHubUrl, 1000));
            });

            WithTempFiles((temp, source) =>
            {
                // 没有来源标记（旧版本留下的半截包）不续传。
                File.WriteAllBytes(temp, new byte[300]);
                Assert.Equal(0, UpdateResume.ReadOffset(temp, source, GitHubUrl, 1000));
            });

            WithTempFiles((temp, source) =>
            {
                // 空文件没有可续的内容。
                File.WriteAllBytes(temp, new byte[0]);
                UpdateResume.RememberSource(source, GitHubUrl);
                Assert.Equal(0, UpdateResume.ReadOffset(temp, source, GitHubUrl, 1000));
            });
        }

        [Fact]
        public void AssetSizeIsOptionalWhenTheSourceDoesNotReportIt()
        {
            WithTempFiles((temp, source) =>
            {
                File.WriteAllBytes(temp, new byte[300]);
                UpdateResume.RememberSource(source, GiteeUrl);

                // 码云资产没有 size：只要来源一致就接着下。
                Assert.Equal(300, UpdateResume.ReadOffset(temp, source, GiteeUrl, 0));
            });
        }

        [Fact]
        public void TotalLengthPrefersContentRangeThenContentLengthPlusOffset()
        {
            var ranged = new ByteArrayContent(new byte[10]);
            ranged.Headers.ContentRange = new ContentRangeHeaderValue(900, 999, 5000);
            Assert.Equal(5000, UpdateResume.TotalLength(ranged.Headers, 900));

            var plain = new ByteArrayContent(new byte[250]);
            Assert.Equal(1250, UpdateResume.TotalLength(plain.Headers, 1000));

            var unknown = new ByteArrayContent(new byte[0]);
            unknown.Headers.ContentLength = null;
            Assert.Equal(0, UpdateResume.TotalLength(unknown.Headers, 0));
            Assert.Equal(0, UpdateResume.TotalLength(null, 0));
        }

        private static void WithTempFiles(Action<string, string> action)
        {
            string directory = Path.Combine(
                Path.GetTempPath(),
                "miaowu-resume-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                action(
                    Path.Combine(directory, "MiaoWu-setup.exe.download"),
                    Path.Combine(directory, "MiaoWu-setup.exe.download.src"));
            }
            finally
            {
                try
                {
                    Directory.Delete(directory, true);
                }
                catch (Exception)
                {
                }
            }
        }
    }
}
