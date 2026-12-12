using System;
using System.IO;
using System.Text;
using MiaoWu.Core.RichContent;
using MiaoWu.Infrastructure.RichContent;
using Xunit;

namespace MiaoWu.Tests.RichContent
{
    /// <summary>
    /// 图表数据文件：CSV / TSV / JSON 的列解析、抽样与错误原因。
    /// 大表不能把上下文撑爆，这类用例固定“只读文件、按上限抽样”的边界。
    /// </summary>
    public sealed class ChartDataLoaderTests
    {
        [Fact]
        public void CsvLoadsLabelsAndSeries()
        {
            string directory = CreateDirectory();
            try
            {
                string path = WriteFile(
                    directory,
                    "daily.csv",
                    "date,chats,tools\n12-08,12,3\n12-09,18,5\n12-10,9,2\n");

                ChartData data;
                string error;
                Assert.True(ChartDataLoader.TryLoad(path, Reference("daily.csv"), out data, out error));
                Assert.Equal(3, data.TotalRows);
                Assert.Equal(3, data.UsedRows);
                Assert.False(data.Sampled);
                Assert.Equal(new[] { "12-08", "12-09", "12-10" }, data.Labels);
                Assert.Equal(2, data.Series.Count);
                Assert.Equal("chats", data.Series[0].Name);
                Assert.Equal(18, data.Series[0].Values[1], 3);
                Assert.Equal("tools", data.Series[1].Name);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [Fact]
        public void CsvHonoursExplicitColumnsAndQuotedFields()
        {
            string directory = CreateDirectory();
            try
            {
                string path = WriteFile(
                    directory,
                    "quoted.csv",
                    "名称,\"数量,个\",备注\n\"A,1\",10,x\nB,20,y\n");

                ChartData data;
                string error;
                Assert.True(ChartDataLoader.TryLoad(
                    path,
                    new ChartDataReference("quoted.csv", "名称", new[] { "数量,个" }),
                    out data,
                    out error));
                Assert.Equal(new[] { "A,1", "B" }, data.Labels);
                Assert.Single(data.Series);
                Assert.Equal(20, data.Series[0].Values[1], 3);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [Fact]
        public void TsvAndJsonFilesLoad()
        {
            string directory = CreateDirectory();
            try
            {
                string tsv = WriteFile(directory, "share.tsv", "name\tcount\n思考\t12\n工具\t30\n");
                ChartData data;
                string error;
                Assert.True(ChartDataLoader.TryLoad(
                    tsv,
                    new ChartDataReference("share.tsv", "name", new[] { "count" }),
                    out data,
                    out error));
                Assert.Equal(new[] { "思考", "工具" }, data.Labels);
                Assert.Equal(30, data.Series[0].Values[1], 3);

                string json = WriteFile(
                    directory,
                    "usage.json",
                    "[{\"day\":\"12-08\",\"chats\":12,\"tools\":3},{\"day\":\"12-09\",\"chats\":18,\"tools\":5}]");
                Assert.True(ChartDataLoader.TryLoad(
                    json,
                    new ChartDataReference("usage.json", "day", new[] { "chats" }),
                    out data,
                    out error));
                Assert.Equal(new[] { "12-08", "12-09" }, data.Labels);
                Assert.Equal(18, data.Series[0].Values[1], 3);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [Fact]
        public void LargeTableIsSampledKeepingFirstAndLast()
        {
            string directory = CreateDirectory();
            try
            {
                var builder = new StringBuilder("day,value\n");
                for (int index = 0; index < 1000; index++)
                {
                    builder.Append("d").Append(index).Append(',').Append(index).Append('\n');
                }

                string path = WriteFile(directory, "big.csv", builder.ToString());
                ChartData data;
                string error;
                Assert.True(ChartDataLoader.TryLoad(
                    path,
                    Reference("big.csv"),
                    240,
                    out data,
                    out error));
                Assert.Equal(1000, data.TotalRows);
                Assert.Equal(240, data.UsedRows);
                Assert.True(data.Sampled);
                Assert.Equal("d0", data.Labels[0]);
                Assert.Equal("d999", data.Labels[data.Labels.Count - 1]);
                Assert.Equal(0, data.Series[0].Values[0], 3);
                Assert.Equal(999, data.Series[0].Values[data.Series[0].Values.Count - 1], 3);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [Fact]
        public void MissingColumnsAndNonNumericCellsAreReported()
        {
            string directory = CreateDirectory();
            try
            {
                string path = WriteFile(directory, "bad.csv", "day,value\n12-08,12\n12-09,n/a\n");

                ChartData data;
                string error;
                Assert.False(ChartDataLoader.TryLoad(
                    path,
                    new ChartDataReference("bad.csv", "missing", new[] { "value" }),
                    out data,
                    out error));
                Assert.Contains("missing", error);

                Assert.False(ChartDataLoader.TryLoad(
                    path,
                    new ChartDataReference("bad.csv", "day", new[] { "value" }),
                    out data,
                    out error));
                Assert.Contains("不是数字", error);
                Assert.Contains("n/a", error);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [Fact]
        public void NonUtf8AndMissingFilesAreRejected()
        {
            string directory = CreateDirectory();
            try
            {
                string path = Path.Combine(directory, "gbk.csv");
                File.WriteAllBytes(path, new byte[] { 0xC8, 0xD5, 0xC6, 0xDA, 0x2C, 0x31, 0x0A });

                ChartData data;
                string error;
                Assert.False(ChartDataLoader.TryLoad(path, Reference("gbk.csv"), out data, out error));
                Assert.Contains("UTF-8", error);

                Assert.False(ChartDataLoader.TryLoad(
                    Path.Combine(directory, "nope.csv"),
                    Reference("nope.csv"),
                    out data,
                    out error));
                Assert.Contains("不存在", error);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        private static ChartDataReference Reference(string path)
        {
            return new ChartDataReference(path, string.Empty, null);
        }

        private static string CreateDirectory()
        {
            string directory = Path.Combine(
                Path.GetTempPath(),
                "miaowu-chart-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            return directory;
        }

        private static string WriteFile(string directory, string name, string content)
        {
            string path = Path.Combine(directory, name);
            File.WriteAllText(path, content, new UTF8Encoding(false));
            return path;
        }
    }
}
