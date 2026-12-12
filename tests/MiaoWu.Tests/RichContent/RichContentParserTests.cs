using System;
using MiaoWu.Core.RichContent;
using MiaoWu.Infrastructure.RichContent;
using Xunit;

namespace MiaoWu.Tests.RichContent
{
    /// <summary>
    /// 回答里的富内容围栏：chart / files / image 的解析与边界。
    /// 解析失败必须给中文原因（渲染层据此显示错误卡），不能抛异常。
    /// </summary>
    public sealed class RichContentParserTests
    {
        [Fact]
        public void ChartParsesLabelsSeriesAndMeta()
        {
            const string Payload = "{\"type\":\"bar\",\"title\":\"近三日对话量\",\"unit\":\"次\","
                + "\"labels\":[\"12-08\",\"12-09\",\"12-10\"],"
                + "\"series\":[{\"name\":\"对话\",\"values\":[12,18,9]},{\"name\":\"工具\",\"values\":[3,5,2]}]}";

            ChartSpec spec;
            string error;
            Assert.True(RichContentParser.TryParseChart(Payload, out spec, out error));
            Assert.Null(error);
            Assert.Equal(ChartKind.Bar, spec.Kind);
            Assert.Equal("近三日对话量", spec.Title);
            Assert.Equal("次", spec.Unit);
            Assert.Equal(new[] { "12-08", "12-09", "12-10" }, spec.Labels);
            Assert.Equal(2, spec.Series.Count);
            Assert.Equal("对话", spec.Series[0].Name);
            Assert.Equal(18, spec.Series[0].Values[1], 3);
            Assert.Empty(spec.Slices);
        }

        [Fact]
        public void ChartParsesDataReferenceColumns()
        {
            ChartSpec spec;
            string error;
            Assert.True(RichContentParser.TryParseChart(
                "{\"type\":\"bar\",\"title\":\"近一年\",\"data\":\"reports/daily.csv\","
                    + "\"x\":\"date\",\"y\":[\"chats\",\"tools\"]}",
                out spec,
                out error));
            Assert.True(spec.HasDataReference);
            Assert.Equal("reports/daily.csv", spec.DataReference.Path);
            Assert.Equal("date", spec.DataReference.LabelColumn);
            Assert.Equal(new[] { "chats", "tools" }, spec.DataReference.ValueColumns);
            Assert.Empty(spec.Labels);
            Assert.Empty(spec.Series);

            Assert.True(RichContentParser.TryParseChart(
                "{\"type\":\"pie\",\"data\":\"reports/share.csv\",\"label\":\"name\",\"value\":\"count\"}",
                out spec,
                out error));
            Assert.True(spec.HasDataReference);
            Assert.Equal("name", spec.DataReference.LabelColumn);
            Assert.Equal(new[] { "count" }, spec.DataReference.ValueColumns);

            // 读表补完数据后仍记得来源，卡片才能写“数据：…”而不是退化成内联图。
            ChartSpec filled = spec.WithSlices(new[] { new ChartSlice("A", 3), new ChartSlice("B", 7) });
            Assert.True(filled.HasDataReference);
            Assert.Equal("reports/share.csv", filled.DataReference.Path);
            Assert.Equal(2, filled.Slices.Count);

            // data 与内联数据只能二选一。
            Assert.False(RichContentParser.TryParseChart(
                "{\"type\":\"line\",\"data\":\"a.csv\",\"labels\":[\"a\"],\"series\":[{\"values\":[1]}]}",
                out spec,
                out error));
            Assert.Contains("二选一", error);
        }

        [Fact]
        public void PieParsesItemsAndRejectsNegativeOrEmpty()
        {
            const string Payload = "{\"type\":\"pie\",\"items\":[{\"label\":\"思考\",\"value\":12.5},"
                + "{\"label\":\"工具\",\"value\":30}]}";

            ChartSpec spec;
            string error;
            Assert.True(RichContentParser.TryParseChart(Payload, out spec, out error));
            Assert.Equal(ChartKind.Pie, spec.Kind);
            Assert.True(spec.IsPie);
            Assert.Equal(2, spec.Slices.Count);
            Assert.Equal(30, spec.Slices[1].Value, 3);
            Assert.Empty(spec.Series);

            Assert.False(RichContentParser.TryParseChart(
                "{\"type\":\"pie\",\"items\":[{\"label\":\"x\",\"value\":-1}]}",
                out spec,
                out error));
            Assert.Contains("不能为负", error);

            Assert.False(RichContentParser.TryParseChart(
                "{\"type\":\"pie\",\"items\":[{\"label\":\"x\",\"value\":0}]}",
                out spec,
                out error));
            Assert.Contains("大于 0", error);
        }

        [Fact]
        public void ChartRejectsBadShapeAndOverflow()
        {
            ChartSpec spec;
            string error;

            // JSON 本身不合法：错误信息要有位置提示。
            Assert.False(RichContentParser.TryParseChart("{", out spec, out error));
            Assert.Contains("JSON", error);

            // series 的数值个数必须与 labels 等长。
            Assert.False(RichContentParser.TryParseChart(
                "{\"type\":\"line\",\"labels\":[\"a\",\"b\"],\"series\":[{\"name\":\"x\",\"values\":[1]}]}",
                out spec,
                out error));
            Assert.Contains("不一致", error);

            // 类型不认识。
            Assert.False(RichContentParser.TryParseChart(
                "{\"type\":\"donut3d\",\"labels\":[\"a\"],\"series\":[{\"values\":[1]}]}",
                out spec,
                out error));
            Assert.Contains("line / bar / pie", error);

            // 超过 12 个分类。
            var labels = new string[13];
            for (int index = 0; index < labels.Length; index++)
            {
                labels[index] = "\"L" + index + "\"";
            }

            Assert.False(RichContentParser.TryParseChart(
                "{\"type\":\"line\",\"labels\":[" + string.Join(",", labels)
                    + "],\"series\":[{\"values\":[1,2,3,4,5,6,7,8,9,10,11,12,13]}]}",
                out spec,
                out error));
            Assert.Contains("12", error);
        }

        [Fact]
        public void FilesParsesItemsAndEmptyPayloadFails()
        {
            const string Payload = "{\"title\":\"改动文件\",\"items\":["
                + "{\"path\":\"src/A.cs\",\"note\":\"入口\"},{\"path\":\"docs/B.md\"}]}";

            FileIndexSpec spec;
            string error;
            Assert.True(RichContentParser.TryParseFiles(Payload, out spec, out error));
            Assert.Equal("改动文件", spec.Title);
            Assert.Equal(2, spec.Items.Count);
            Assert.Equal("src/A.cs", spec.Items[0].Path);
            Assert.Equal("入口", spec.Items[0].Note);
            Assert.Equal(string.Empty, spec.Items[1].Note);

            Assert.False(RichContentParser.TryParseFiles("{\"items\":[]}", out spec, out error));
            Assert.Contains("items", error);

            Assert.False(RichContentParser.TryParseFiles("{\"items\":[{\"note\":\"x\"}]}", out spec, out error));
            Assert.Contains("path", error);
        }

        [Fact]
        public void ImageParsesPathAndCaption()
        {
            ImageSpec spec;
            string error;
            Assert.True(RichContentParser.TryParseImage(
                "{\"path\":\"docs/a.png\",\"caption\":\"架构\"}",
                out spec,
                out error));
            Assert.Equal("docs/a.png", spec.Path);
            Assert.Equal("架构", spec.Caption);

            Assert.False(RichContentParser.TryParseImage("{}", out spec, out error));
            Assert.Contains("path", error);

            Assert.False(RichContentParser.TryParseImage("[]", out spec, out error));
            Assert.Contains("对象", error);
        }

        [Fact]
        public void LongFieldsAreClippedInsteadOfRejected()
        {
            string longLabel = new string('长', 60);
            ChartSpec spec;
            string error;
            Assert.True(RichContentParser.TryParseChart(
                "{\"type\":\"line\",\"labels\":[\"" + longLabel + "\"],\"series\":[{\"values\":[1]}]}",
                out spec,
                out error));
            Assert.EndsWith("…", spec.Labels[0]);
            Assert.True(spec.Labels[0].Length <= 25);
        }
    }
}
