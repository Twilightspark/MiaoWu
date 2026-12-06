using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MiaoWu.Core.Agents.Tools
{
    /// <summary>
    /// 命令沙箱的宿主契约：把一次命令执行限制在工作区内（受限令牌 + 目录 ACL），
    /// 让“默认权限”档可以在不弹审批的情况下执行命令。
    /// </summary>
    /// <remarks>
    /// Core 只声明“能不能限制、怎么启动”，Win32 细节全部留在 Infrastructure：
    /// 受限令牌、Low 完整性、ACL 授权都不得出现在这一层。
    /// </remarks>
    public interface ICommandSandbox
    {
        /// <summary>沙箱是否可用（受限令牌与工作区 ACL 都准备好了）。</summary>
        bool IsAvailable { get; }

        /// <summary>一句话状态：已启用，或不可用的具体原因（写进审批说明与诊断）。</summary>
        string Detail { get; }

        /// <summary>
        /// 用受限令牌启动命令。不可用或启动失败时抛 <see cref="InvalidOperationException"/>，
        /// 调用方据此回退到普通执行路径（普通路径仍走审批）。
        /// </summary>
        ISandboxedProcess Start(SandboxCommand command);
    }

    /// <summary>一次沙箱内启动所需的参数；与 <see cref="System.Diagnostics.ProcessStartInfo"/> 的最小子集对应。</summary>
    public sealed class SandboxCommand
    {
        /// <summary>可执行文件（例如 powershell.exe）。</summary>
        public string FileName { get; set; }

        /// <summary>完整命令行参数；按原样交给 CreateProcessAsUser。</summary>
        public string Arguments { get; set; }

        /// <summary>工作目录；必须是工作区内已存在的目录。</summary>
        public string WorkingDirectory { get; set; }

        /// <summary>子进程的 TEMP / TMP；为空时不改写环境变量。</summary>
        public string TempDirectory { get; set; }
    }

    /// <summary>沙箱内启动的进程：标准输出 / 错误是只读流，进程树随句柄释放一起终止。</summary>
    public interface ISandboxedProcess : IDisposable
    {
        int Id { get; }

        Stream StandardOutput { get; }

        Stream StandardError { get; }

        bool HasExited { get; }

        /// <summary>已退出时的退出码；未退出时为 -1。</summary>
        int ExitCode { get; }

        /// <summary>等进程退出；取消令牌触发时返回已观察到的退出码，由调用方决定是否杀进程。</summary>
        Task<int> WaitForExitAsync(CancellationToken cancellationToken);

        /// <summary>终止整个进程树（Job 对象）。</summary>
        void Kill();
    }

    /// <summary>
    /// 工具自己回答“这次调用会不会被限制在工作区内”。
    /// 命令类工具（<c>pwsh</c>）回答的是命令沙箱是否覆盖这次命令；文件类工具（<c>write</c> / <c>edit</c>）
    /// 回答的是目标路径是否一定能被路径沙箱接受。调度器据此决定“默认权限”档是否跳过审批：
    /// 只有确实受限的调用才自动放行，后台任务、沙箱不可用、越界路径仍然逐次审批。
    /// </summary>
    public interface IToolSandboxAware
    {
        bool IsConfinedToWorkspace(ToolCall call, ToolContext context);
    }
}
