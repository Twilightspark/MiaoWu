using System;
using System.Collections.Generic;
using System.IO;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Sandbox;
using MiaoWu.Infrastructure.Tools;
using Xunit;

namespace MiaoWu.Tests.Tools
{
    /// <summary>命令沙箱的纯逻辑契约：SID 派生、审批裁决、工具侧“是否受限”的判断、环境块。</summary>
    public sealed class CommandSandboxTests
    {
        [Fact]
        public void CapabilitySidIsDeterministicAndPathScoped()
        {
            string first = WorkspaceCapabilitySid.FromWorkspaceRoot(@"D:\Work\Demo");
            string second = WorkspaceCapabilitySid.FromWorkspaceRoot(@"D:\Work\Demo");
            string other = WorkspaceCapabilitySid.FromWorkspaceRoot(@"D:\Work\Demo2");

            Assert.Equal(first, second);
            Assert.NotEqual(first, other);
            Assert.StartsWith("S-1-4-", first);
            Assert.Equal(5, first.Split('-').Length);
        }

        [Theory]
        [InlineData(@"D:\Work\Demo\", @"D:\Work\Demo")]
        [InlineData(@"d:\work\demo", @"D:\WORK\DEMO")]
        [InlineData(@"D:\Work\Demo\.", @"D:\WORK\DEMO")]
        public void CapabilitySidNormalizesTrailingSeparatorAndCase(string left, string right)
        {
            Assert.Equal(
                WorkspaceCapabilitySid.FromWorkspaceRoot(right),
                WorkspaceCapabilitySid.FromWorkspaceRoot(left));
        }

        [Theory]
        [InlineData(PermissionMode.WorkspaceWrite, true, PermissionAccess.Auto)]
        [InlineData(PermissionMode.WorkspaceWrite, false, PermissionAccess.Ask)]
        [InlineData(PermissionMode.FullAccess, true, PermissionAccess.Auto)]
        [InlineData(PermissionMode.ReadOnly, true, PermissionAccess.DenyReadOnly)]
        public void ConfinedCommandAutoRunsOnlyInWorkspaceMode(
            PermissionMode mode,
            bool confined,
            PermissionAccess expected)
        {
            PermissionAccess actual = PermissionPolicy.Evaluate(
                mode,
                ToolApprovalPolicy.Ask,
                ToolNames.Pwsh,
                true,
                ToolRisk.High,
                confined);

            Assert.Equal(expected, actual);
        }

        [Fact]
        public void ConfinementDoesNotApplyToNonCommandTools()
        {
            // 写文件等工具即使调用方误传 confined，也只由权限档位裁决。
            PermissionAccess access = PermissionPolicy.Evaluate(
                PermissionMode.WorkspaceWrite,
                ToolApprovalPolicy.Ask,
                ToolNames.Write,
                true,
                ToolRisk.High);

            Assert.Equal(PermissionAccess.Ask, access);
        }

        [Fact]
        public void PwshConfinementFollowsSandboxAvailabilityAndMode()
        {
            using (var fixture = new PwshFixture())
            {
                fixture.Sandbox.IsAvailable = true;
                fixture.Context.PermissionMode = PermissionMode.WorkspaceWrite;
                Assert.True(fixture.Tool.IsConfinedToWorkspace(fixture.Call(false), fixture.Context));

                // 后台任务不在沙箱里跑：必须继续逐次审批。
                Assert.False(fixture.Tool.IsConfinedToWorkspace(fixture.Call(true), fixture.Context));

                // 完全权限档不用沙箱。
                fixture.Context.PermissionMode = PermissionMode.FullAccess;
                Assert.False(fixture.Tool.IsConfinedToWorkspace(fixture.Call(false), fixture.Context));

                // 沙箱不可用（例如 ACL 写不动）时回退到审批。
                fixture.Context.PermissionMode = PermissionMode.WorkspaceWrite;
                fixture.Sandbox.IsAvailable = false;
                Assert.False(fixture.Tool.IsConfinedToWorkspace(fixture.Call(false), fixture.Context));

                // 没有沙箱上下文。
                fixture.Context.CommandSandbox = null;
                Assert.False(fixture.Tool.IsConfinedToWorkspace(fixture.Call(false), fixture.Context));
            }
        }

        [Fact]
        public void PwshConfinementUsesLivePermissionMode()
        {
            using (var fixture = new PwshFixture())
            {
                fixture.Sandbox.IsAvailable = true;
                fixture.Context.PermissionMode = PermissionMode.WorkspaceWrite;
                fixture.Context.PermissionModeProvider = () => PermissionMode.FullAccess;

                Assert.False(fixture.Tool.IsConfinedToWorkspace(fixture.Call(false), fixture.Context));
            }
        }

        [Fact]
        public void SandboxEnvironmentPointsTempIntoWorkspace()
        {
            string temp = Path.Combine("D:\\Work\\Demo", ".miaowu", "cache", "sandbox-temp");
            IReadOnlyList<string> entries = SandboxDiagnostics.PreviewEnvironment(temp);

            Assert.Contains("TEMP=" + temp, entries);
            Assert.Contains("TMP=" + temp, entries);
            Assert.Equal(1, CountKey(entries, "TEMP"));
            Assert.Equal(1, CountKey(entries, "TMP"));

            // Windows 要求环境块按不区分大小写排序。
            for (int i = 1; i < entries.Count; i++)
            {
                Assert.True(
                    string.Compare(entries[i - 1], entries[i], StringComparison.OrdinalIgnoreCase) <= 0,
                    "环境块未排序：" + entries[i - 1] + " / " + entries[i]);
            }
        }

        private static int CountKey(IReadOnlyList<string> entries, string key)
        {
            int count = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                int index = entries[i].IndexOf('=');
                if (index > 0 && string.Equals(entries[i].Substring(0, index), key, StringComparison.OrdinalIgnoreCase))
                {
                    count++;
                }
            }

            return count;
        }

        private sealed class PwshFixture : IDisposable
        {
            private readonly string _workspace;

            public PwshFixture()
            {
                _workspace = Path.Combine(
                    Path.GetTempPath(),
                    "miaowu-sandbox-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(_workspace);

                Sandbox = new FakeSandbox { IsAvailable = true };
                Context = new ToolContext
                {
                    SessionId = "s1",
                    WorkspaceId = "w1",
                    WorkspaceRoot = _workspace,
                    Sandbox = new WorkspacePathSandbox(_workspace, FileSystemPathProbe.Instance),
                    CommandSandbox = Sandbox,
                    PermissionMode = PermissionMode.WorkspaceWrite,
                    CallId = "call-1",
                    Now = DateTimeOffset.UtcNow
                };
            }

            public PwshTool Tool { get; } = new PwshTool();

            public FakeSandbox Sandbox { get; }

            public ToolContext Context { get; }

            public ToolCall Call(bool background)
            {
                var args = JsonValue.NewObject();
                args.Add("command", JsonValue.From("Write-Output 'hi'"));
                if (background)
                {
                    args.Add("run_in_background", JsonValue.From(true));
                }

                return new ToolCall
                {
                    Id = "call-1",
                    Name = ToolNames.Pwsh,
                    ArgumentsJson = JsonWriter.Write(args)
                };
            }

            public void Dispose()
            {
                try
                {
                    if (Directory.Exists(_workspace))
                    {
                        Directory.Delete(_workspace, true);
                    }
                }
                catch (IOException)
                {
                }
            }
        }

        private sealed class FakeSandbox : ICommandSandbox
        {
            public bool IsAvailable { get; set; }

            public string Detail
            {
                get { return IsAvailable ? "测试沙箱" : "测试沙箱不可用"; }
            }

            public ISandboxedProcess Start(SandboxCommand command)
            {
                throw new InvalidOperationException("测试用沙箱不启动进程。");
            }
        }
    }
}
