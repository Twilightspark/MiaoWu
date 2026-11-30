using System;
using System.Collections.Generic;
using System.IO;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Conversations;

namespace MiaoWu.Infrastructure.Sandbox
{
    /// <summary>
    /// Windows 上的命令沙箱：受限令牌 + 工作区 ACL + Low 完整性。
    /// 一个工作区一个实例（工厂会复用），初始化失败只影响自己，命令回退到逐次审批。
    /// </summary>
    /// <remarks>
    /// 初始化是惰性的：第一次真正要执行命令时才去改 ACL、建令牌。失败原因保存在
    /// <see cref="Detail"/> 里，UI 与诊断脚本都能看到，不会静默降级成“沙箱外执行”。
    /// </remarks>
    public sealed class WindowsCommandSandbox : ICommandSandbox
    {
        private const string SandboxTempDirectoryName = "sandbox-temp";

        private readonly string _workspaceRoot;
        private readonly string _tempDirectory;
        private readonly object _gate = new object();
        private RestrictedToken _token;
        private bool _initialized;
        private string _detail = "命令沙箱尚未初始化";

        public WindowsCommandSandbox(string workspaceRoot)
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                throw new ArgumentException("工作区路径不能为空。", nameof(workspaceRoot));
            }

            _workspaceRoot = workspaceRoot;
            _tempDirectory = Path.Combine(
                AgentWorkspaceLayout.GetCacheDirectory(workspaceRoot),
                SandboxTempDirectoryName);
        }

        public bool IsAvailable
        {
            get
            {
                EnsureInitialized();
                return _token != null;
            }
        }

        public string Detail
        {
            get
            {
                EnsureInitialized();
                return _detail;
            }
        }

        /// <summary>工作区能力 SID（诊断用；未初始化时也能算出来）。</summary>
        public string CapabilitySid
        {
            get { return WorkspaceCapabilitySid.FromWorkspaceRoot(_workspaceRoot); }
        }

        public ISandboxedProcess Start(SandboxCommand command)
        {
            EnsureInitialized();
            RestrictedToken token = _token;
            if (token == null)
            {
                throw new InvalidOperationException("命令沙箱不可用：" + _detail);
            }

            return SandboxedProcess.Start(token, command);
        }

        private void EnsureInitialized()
        {
            lock (_gate)
            {
                if (_initialized)
                {
                    return;
                }

                _initialized = true;
                try
                {
                    string programDirectory = AppDomain.CurrentDomain.BaseDirectory;
                    if (Overlaps(programDirectory, _workspaceRoot))
                    {
                        _detail = "工作区与程序目录重叠，不能把程序目录降到 Low 完整性";
                        return;
                    }

                    Directory.CreateDirectory(_tempDirectory);

                    string capabilitySid = WorkspaceCapabilitySid.FromWorkspaceRoot(_workspaceRoot);
                    using (SandboxSid capability = SandboxSid.FromString(capabilitySid))
                    using (SandboxSid world = SandboxSid.WellKnown(SandboxNative.WinWorldSid))
                    using (SandboxSid lowLabel = SandboxSid.WellKnown(SandboxNative.WinLowLabelSid))
                    {
                        WindowsAclGrant.EnsureGrant(_workspaceRoot, capability, world, lowLabel);
                    }

                    _token = RestrictedTokenFactory.Create(capabilitySid);
                    _detail = "受限令牌 + 工作区 ACL（只能写工作区）";
                }
                catch (Exception exception)
                {
                    _token = null;
                    _detail = "命令沙箱不可用：" + exception.Message;
                }
            }
        }

        /// <summary>两个目录是否有包含关系（任意方向）。</summary>
        private static bool Overlaps(string first, string second)
        {
            string a = Normalize(first);
            string b = Normalize(second);
            if (a.Length == 0 || b.Length == 0)
            {
                return false;
            }

            return a == b
                || a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private static string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }
    }

    /// <summary>
    /// 按工作区复用沙箱实例：同一个工作区的多个会话共用一份令牌与一次 ACL 授权，
    /// 避免每开一个会话就重复检查 / 重写目录安全描述符。
    /// </summary>
    public static class CommandSandboxFactory
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, WindowsCommandSandbox> Cache =
            new Dictionary<string, WindowsCommandSandbox>(StringComparer.OrdinalIgnoreCase);

        /// <summary>取（或创建）工作区对应的沙箱；参数为空时返回 <c>null</c>。</summary>
        public static ICommandSandbox ForWorkspace(string workspaceRoot)
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                return null;
            }

            string key = WorkspaceCapabilitySid.NormalizeRoot(workspaceRoot);
            if (key.Length == 0)
            {
                return null;
            }

            lock (Gate)
            {
                WindowsCommandSandbox sandbox;
                if (!Cache.TryGetValue(key, out sandbox))
                {
                    sandbox = new WindowsCommandSandbox(workspaceRoot);
                    Cache[key] = sandbox;
                }

                return sandbox;
            }
        }

        /// <summary>清空缓存（测试与“重建工作区”用）。</summary>
        public static void Reset()
        {
            lock (Gate)
            {
                Cache.Clear();
            }
        }
    }
}
