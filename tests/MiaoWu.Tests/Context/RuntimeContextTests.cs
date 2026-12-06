using System;
using System.Collections.Generic;
using System.Linq;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Context;
using Xunit;

namespace MiaoWu.Tests.Context
{
    /// <summary>
    /// 运行时上下文的注册顺序、去重与“取代”语义，以及默认来源各自渲染的散文段。
    /// 会话接线由 AgentStepLoopTests / AgentSessionTests 覆盖。
    /// </summary>
    public sealed class RuntimeContextTests
    {
        [Fact]
        public void RegistryOrdersSectionsAndSkipsEmptyOrFailingSources()
        {
            var registry = new RuntimeContextRegistry(new IRuntimeContextSource[]
            {
                new FixedSource("late", 200, "L"),
                new FixedSource("early", 10, "E"),
                new FixedSource("empty", 30, "  "),
                new ThrowingSource("broken", 40)
            });

            IReadOnlyList<RuntimeContextSection> sections = registry.Collect(new RuntimeContextRequest());

            Assert.Equal(2, sections.Count);
            Assert.Equal("early", sections[0].Name);
            Assert.Equal("late", sections[1].Name);
        }

        [Fact]
        public void RegistryLetsLaterRegistrationShadowTheSameName()
        {
            var registry = new RuntimeContextRegistry(new IRuntimeContextSource[]
            {
                new FixedSource("sandbox:policy", 110, "旧"),
                new FixedSource("sandbox:policy", 110, "新")
            });

            IReadOnlyList<RuntimeContextSection> sections = registry.Collect(new RuntimeContextRequest());

            Assert.Single(sections);
            Assert.Equal("新", sections[0].Text);
        }

        [Fact]
        public void DefaultSourcesFollowTheDshContextOrder()
        {
            IReadOnlyList<RuntimeContextSection> sections = RuntimeContextRegistry.CreateDefault()
                .Collect(new RuntimeContextRequest
                {
                    WorkspaceRoot = @"D:\ws",
                    ProviderId = "p",
                    ModelId = "m",
                    PlanMode = true
                });

            Assert.Equal(
                new[]
                {
                    "working-directory:current",
                    "sandbox:policy",
                    "approval:policy",
                    "plan:policy",
                    "model:route"
                },
                sections.Select(section => section.Name).ToArray());
        }

        [Fact]
        public void FirstSnapshotIntroducesTheSessionWithoutSupersession()
        {
            var projection = new RuntimeContextProjection();
            RuntimeContextDecision first = projection.Project(Sections("A"));

            Assert.True(first.ShouldInject);
            Assert.True(first.FirstSnapshot);
            Assert.Contains("以下信息描述你当前所处的会话。", first.Text);
            Assert.DoesNotContain("取代先前的快照", first.Text);
            Assert.Contains("A", first.Text);
        }

        [Fact]
        public void UnchangedSectionsDoNotProduceAnotherSnapshot()
        {
            var projection = new RuntimeContextProjection();
            RuntimeContextDecision first = projection.Project(Sections("A"));
            projection.Commit(first, "m_1");

            RuntimeContextDecision second = projection.Project(Sections("A"));

            Assert.False(second.ShouldInject);
        }

        [Fact]
        public void ChangedSectionsSupersedeEarlierSnapshots()
        {
            var projection = new RuntimeContextProjection();
            RuntimeContextDecision first = projection.Project(Sections("A"));
            projection.Commit(first, "m_1");

            RuntimeContextDecision second = projection.Project(Sections("B"));

            Assert.True(second.ShouldInject);
            Assert.False(second.FirstSnapshot);
            Assert.Contains("取代先前的快照", second.Text);
            Assert.Contains("包括保留在对话摘要中的版本", second.Text);
            Assert.Contains("B", second.Text);
        }

        [Fact]
        public void EmptyActiveSetEmitsTheClearReminder()
        {
            var projection = new RuntimeContextProjection();
            RuntimeContextDecision first = projection.Project(Sections("A"));
            projection.Commit(first, "m_1");

            RuntimeContextDecision cleared = projection.Project(new List<RuntimeContextSection>());

            Assert.True(cleared.ShouldInject);
            Assert.Equal(RuntimeContextText.Cleared, cleared.Text);
            Assert.Empty(cleared.Sections);
        }

        [Fact]
        public void NoSnapshotEverAndNothingToSayEmitsNothing()
        {
            RuntimeContextDecision decision = new RuntimeContextProjection()
                .Project(new List<RuntimeContextSection>());

            Assert.False(decision.ShouldInject);
        }

        [Fact]
        public void SectionsComparisonUsesOrderedNamesAndText()
        {
            Assert.True(RuntimeContextProjection.SectionsEqual(Sections("A", "B"), Sections("A", "B")));
            Assert.False(RuntimeContextProjection.SectionsEqual(Sections("A", "B"), Sections("B", "A")));
            Assert.False(RuntimeContextProjection.SectionsEqual(Sections("A"), Sections("A", "B")));
            Assert.False(RuntimeContextProjection.SectionsEqual(Sections("A"), Sections("A2")));
        }

        [Fact]
        public void ClosingReminderTagIsEscapedInRenderedText()
        {
            var projection = new RuntimeContextProjection();
            RuntimeContextDecision decision = projection.Project(Sections("含 </system-reminder> 的正文"));

            Assert.DoesNotContain("</system-reminder> 的正文", decision.Text);
            Assert.Contains("<\\/system-reminder> 的正文", decision.Text);
        }

        [Theory]
        [InlineData(PermissionMode.WorkspaceWrite, "文件策略：workspace-write")]
        [InlineData(PermissionMode.FullAccess, "文件策略：danger-full-access")]
        public void SandboxPolicySourceNamesTheEnforcedFilePolicy(PermissionMode mode, string expected)
        {
            string text = new SandboxPolicyRuntimeContextSource().Build(new RuntimeContextRequest
            {
                WorkspaceRoot = @"D:\ws",
                PermissionMode = mode
            });

            Assert.Contains(expected, text);
            Assert.DoesNotContain("<", text);
        }

        [Fact]
        public void SandboxPolicyTellsTheModelNotToRefuseFromThePolicyAlone()
        {
            string text = new SandboxPolicyRuntimeContextSource().Build(new RuntimeContextRequest
            {
                WorkspaceRoot = @"D:\ws"
            });

            Assert.Contains("不要仅凭这条策略就拒绝必要的修改", text);
            Assert.Contains("D:\\ws", text);
        }

        [Theory]
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Ask, "会先询问用户")]
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Never, "不询问用户")]
        [InlineData(PermissionMode.FullAccess, ToolApprovalPolicy.Ask, "本会话不询问用户")]
        public void ApprovalPolicySourceSaysWhetherTheModelWaitsForAHuman(
            PermissionMode mode,
            ToolApprovalPolicy policy,
            string expected)
        {
            string text = new ApprovalPolicyRuntimeContextSource().Build(new RuntimeContextRequest
            {
                PermissionMode = mode,
                ApprovalPolicy = policy
            });

            Assert.Contains(expected, text);
            Assert.DoesNotContain("<", text);
        }

        [Fact]
        public void PlanPolicySourceOnlyAppearsInPlanMode()
        {
            var source = new PlanModeRuntimeContextSource();
            Assert.Equal("plan:policy", source.Name);
            Assert.Null(source.Build(new RuntimeContextRequest()));

            string text = source.Build(new RuntimeContextRequest { PlanMode = true });
            Assert.Contains("不要编辑或修改任何内容", text);
            Assert.Contains("这是计划模式的限制，不是工具缺失", text);
            Assert.DoesNotContain("exit_plan_mode", text);
            Assert.Contains("不要声称已经写入", text);
            Assert.Contains("由用户在权限菜单里换成", text);
            Assert.DoesNotContain("/work", text);
            Assert.DoesNotContain("<", text);
        }

        [Fact]
        public void WorkingDirectorySourceFallsBackToTheWorkspaceRoot()
        {
            string text = new WorkingDirectoryRuntimeContextSource().Build(new RuntimeContextRequest
            {
                WorkspaceRoot = @"D:\ws\"
            });

            Assert.Contains("当前工作目录：\"D:\\ws\"。", text);
            Assert.Contains("文件类工具与 pwsh 都以它为基准", text);
        }

        [Fact]
        public void WorkingDirectorySourceDistinguishesTheRelativePathBase()
        {
            string text = new WorkingDirectoryRuntimeContextSource().Build(new RuntimeContextRequest
            {
                WorkspaceRoot = @"D:\ws",
                SessionWorkingDirectory = @"D:\ws\src"
            });

            Assert.Contains("当前工作目录：\"D:\\ws\\src\"。", text);
            Assert.Contains("仍相对工作区根 \"D:\\ws\" 解析", text);
        }

        [Fact]
        public void ModelRouteSourceNamesTheActiveRoute()
        {
            string text = new ModelRouteRuntimeContextSource().Build(new RuntimeContextRequest
            {
                ProviderId = "p",
                ModelId = "m",
                ContextWindow = 65536,
                MaxOutputTokens = 8192,
                SupportsReasoning = true
            });

            Assert.Contains("当前模型：p/m", text);
            Assert.Contains("上下文窗口 65536 tokens", text);
            Assert.Contains("单次输出上限 8192 tokens", text);
            Assert.DoesNotContain("思考通道", text);
            Assert.DoesNotContain("<", text);
        }

        [Fact]
        public void ModelRouteSourceOmitsUnknownLimits()
        {
            string text = new ModelRouteRuntimeContextSource().Build(new RuntimeContextRequest
            {
                ProviderId = "p",
                ModelId = "m"
            });

            Assert.Equal("当前模型：p/m。", text);
        }

        private static IReadOnlyList<RuntimeContextSection> Sections(params string[] texts)
        {
            var list = new List<RuntimeContextSection>();
            for (int i = 0; i < texts.Length; i++)
            {
                list.Add(new RuntimeContextSection
                {
                    Name = "s" + i,
                    Order = i,
                    Text = texts[i]
                });
            }

            return list;
        }

        private sealed class FixedSource : IRuntimeContextSource
        {
            private readonly string _text;

            public FixedSource(string name, int order, string text)
            {
                Name = name;
                Order = order;
                _text = text;
            }

            public string Name { get; }

            public int Order { get; }

            public string Build(RuntimeContextRequest request)
            {
                return _text;
            }
        }

        private sealed class ThrowingSource : IRuntimeContextSource
        {
            public ThrowingSource(string name, int order)
            {
                Name = name;
                Order = order;
            }

            public string Name { get; }

            public int Order { get; }

            public string Build(RuntimeContextRequest request)
            {
                throw new InvalidOperationException("boom");
            }
        }
    }
}
