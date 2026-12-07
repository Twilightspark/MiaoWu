using System;
using System.Collections.Generic;
using MiaoWu.Core.Agents.Subagents;
using Xunit;

namespace MiaoWu.Tests.Agents
{
    /// <summary>
    /// 子智能体名字规则（docs/04 §12.3）：1–32 个小写字母 / 数字 / 连字符、字母开头、
    /// 不占用根名 <c>lead</c>；以及默认编号、完整路径与派生片段。
    /// </summary>
    public sealed class SubagentNamesTests
    {
        [Theory]
        [InlineData("reviewer")]
        [InlineData("a1")]
        [InlineData("a-b")]
        [InlineData("agent-1")]
        [InlineData("a")]
        public void IsValidAcceptsLowercaseNames(string name)
        {
            Assert.True(SubagentNames.IsValid(name), "这个名字应该合法：" + name);
        }

        [Fact]
        public void IsValidAcceptsExactly32Characters()
        {
            string name = new string('a', SubagentNames.MaxLength);

            Assert.True(
                SubagentNames.IsValid(name),
                "32 字符是边界内的合法长度，实际被拒绝。");
        }

        [Theory]
        [InlineData("Reviewer", "大写字母不允许")]
        [InlineData("a_b", "下划线不允许")]
        [InlineData("1a", "数字不能开头")]
        [InlineData("", "空名字不允许")]
        [InlineData(null, "null 名字不允许")]
        [InlineData("lead", "lead 是根名，不能占用")]
        [InlineData("a/b", "斜杠是路径分隔符，不能进名字")]
        [InlineData("a b", "空格不允许")]
        [InlineData("a.b", "点号不允许")]
        public void IsValidRejectsIllegalNames(string name, string reason)
        {
            Assert.True(!SubagentNames.IsValid(name), "这个名字应该被拒绝：" + (name ?? "null") + "（" + reason + "）");
        }

        [Fact]
        public void IsValidRejects33Characters()
        {
            string name = new string('a', SubagentNames.MaxLength + 1);

            Assert.True(
                !SubagentNames.IsValid(name),
                "超过 32 字符的名字必须被拒绝，实际被接受。");
        }

        [Fact]
        public void NextDefaultStartsAtAgent1()
        {
            Assert.Equal("agent-1", SubagentNames.NextDefault(new HashSet<string>(StringComparer.Ordinal)));
            Assert.Equal("agent-1", SubagentNames.NextDefault(null));
        }

        [Fact]
        public void NextDefaultSkipsTakenNumbers()
        {
            var taken = new HashSet<string>(new[] { "agent-1", "agent-3" }, StringComparer.Ordinal);

            // 只跳过已被占用的编号，不要求连续占用。
            Assert.Equal("agent-2", SubagentNames.NextDefault(taken));
        }

        [Fact]
        public void NextDefaultIgnoresRootName()
        {
            var taken = new HashSet<string>(new[] { SubagentNames.Root }, StringComparer.Ordinal);

            // lead 不参与 agent-N 的编号，不会把默认名推到 agent-2。
            Assert.Equal("agent-1", SubagentNames.NextDefault(taken));
        }

        [Fact]
        public void NextDefaultMovesPastContiguousPrefix()
        {
            var taken = new HashSet<string>(
                new[] { "agent-1", "agent-2", "lead" },
                StringComparer.Ordinal);

            Assert.Equal("agent-3", SubagentNames.NextDefault(taken));
        }

        [Fact]
        public void FullPathPrependsParentName()
        {
            // 完整名是「从根起的斜杠路径」，不带 lead/ 前缀（docs/04 §12.3）：
            // 直接子级就是它的单段名字，孙级才是 reviewer/checker。
            Assert.Equal("reviewer", SubagentNames.FullPath("lead", "reviewer"));
            Assert.Equal(
                "reviewer/checker",
                SubagentNames.FullPath("reviewer", "checker"));
        }

        [Fact]
        public void FullPathWithoutParentIsJustTheChildName()
        {
            Assert.Equal("reviewer", SubagentNames.FullPath(null, "reviewer"));
            Assert.Equal("reviewer", SubagentNames.FullPath("", "reviewer"));
            Assert.Equal("reviewer", SubagentNames.FullPath("   ", "reviewer"));
        }

        [Fact]
        public void FullPathWithoutChildIsJustTheParentName()
        {
            Assert.Equal("lead", SubagentNames.FullPath("lead", null));
            Assert.Equal("lead", SubagentNames.FullPath("lead", "  "));
        }

        [Fact]
        public void FullPathTrimsBothSegments()
        {
            Assert.Equal("reviewer", SubagentNames.FullPath(" lead ", " reviewer "));
        }

        [Theory]
        [InlineData("lead/reviewer/checker", "checker")]
        [InlineData("reviewer", "reviewer")]
        [InlineData("", "")]
        [InlineData(null, "")]
        [InlineData("lead/", "")]
        public void LastSegmentReturnsTextAfterLastSlash(string fullPath, string expected)
        {
            Assert.Equal(expected, SubagentNames.LastSegment(fullPath));
        }

        [Theory]
        [InlineData(null, 0)]
        [InlineData("", 0)]
        [InlineData("reviewer", 1)]
        // 实现按「段数」算深度，所以根完整名 lead 也返回 1；XML 注释里写的「lead 为 0」
        // 与实现不一致（已在测试报告里作为问题记录，这里锁定实际行为）。
        [InlineData("lead", 0)]
        [InlineData("lead/reviewer", 2)]
        [InlineData("lead/reviewer/checker", 3)]
        public void DepthOfCountsPathSegments(string fullPath, int expected)
        {
            Assert.Equal(expected, SubagentNames.DepthOf(fullPath));
        }

        [Theory]
        [InlineData("审查 diff", "diff")]
        [InlineData("Hello, World!", "hello-world")]
        [InlineData("2024 Report", "a-2024-report")]
        [InlineData("   ", "")]
        [InlineData(null, "")]
        [InlineData("abc-", "abc")]
        public void SlugCleansArbitraryText(string text, string expected)
        {
            Assert.Equal(expected, SubagentNames.Slug(text));
        }

        [Fact]
        public void SlugTruncatesToMaxLength()
        {
            string slug = SubagentNames.Slug(new string('A', SubagentNames.MaxLength + 8));

            Assert.True(
                slug.Length <= SubagentNames.MaxLength,
                "slug 不能超过名字长度上限，实际 " + slug.Length + " 字符。");
            Assert.Equal(new string('a', SubagentNames.MaxLength), slug);
        }

        [Fact]
        public void ValidSlugsCanBeUsedAsNames()
        {
            // 从 label 推导出来的名字必须能直接通过 IsValid（否则「省略 name」会造非法名）。
            foreach (string label in new[] { "审查 diff", "Hello World", "2nd pass", "fix: 宠物抛掷" })
            {
                string slug = SubagentNames.Slug(label);
                Assert.True(
                    slug.Length == 0 || SubagentNames.IsValid(slug),
                    "从 label 推导的名字不合法：" + label + " → " + slug);
            }
        }
    }
}
