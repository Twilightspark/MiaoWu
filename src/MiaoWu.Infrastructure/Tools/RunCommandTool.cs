using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Text;
using MiaoWu.Infrastructure.Sandbox;

namespace MiaoWu.Infrastructure.Tools
{
    /// <summary>
    /// pwsh：在工作区内执行 Windows PowerShell 命令（不加载 profile、不提权）。
    /// 命令默认需要审批（由会话权限档位与全局审批策略决定），默认 120 秒超时（上限 10 分钟），取消/超时会杀掉整个进程树。
    /// “默认权限”档在命令沙箱可用时用受限令牌启动：越界写入由 ACL 拒绝，不再逐次弹审批。
    /// </summary>
    public sealed class PwshTool : IAgentTool, IToolRiskEvaluator, IToolAuditRedactor, IToolSandboxAware
    {
        private const int MaxCommandLength = 4000;
        private const int MaxDescriptionLength = 400;
        private const int MaxPathLength = 400;
        private const int DefaultTimeoutMs = 120000;
        private const int MaxTimeoutMs = 600000;
        private const int MaxOutputBytes = 1024 * 1024;

        // 进程退出后等管道读取线程收尾的上限：正常退出时读到 EOF 就结束，
        // 只有子进程继承了写端才会卡住（见 WaitForReadersAsync）。
        private const int GracefulReaderDrainMs = 5000;
        private const int KilledReaderDrainMs = 2000;

        // 运行期统一 UTF-8：把控制台输出代码页切到 65001，子进程与重定向字节都按 UTF-8 生成。
        // 与 DSH 的 ENCODING_PREAMBLE 等价；DSH 用 [System.Text.UTF8Encoding]::new($false)，
        // 这里用 New-Object 以保持 Windows 7 自带 PowerShell 2.0 也能执行。
        private const string Utf8Prelude =
            "$ProgressPreference='SilentlyContinue'; "
            + "[Console]::OutputEncoding=New-Object System.Text.UTF8Encoding -ArgumentList $false; "
            + "$OutputEncoding=New-Object System.Text.UTF8Encoding -ArgumentList $false; ";

        private readonly BackgroundJobRegistry _jobs;

        public PwshTool(BackgroundJobRegistry jobs = null)
        {
            _jobs = jobs;
        }

        public string Name
        {
            get { return ToolNames.Pwsh; }
        }

        public string Description
        {
            get
            {
                return "在工作区内执行 PowerShell 命令（Windows PowerShell，无 profile）。参数：description（必填，主动语态一句话说明这条命令做什么，"
                    + "5–10 个词，会显示在工具行与审批标题上）、command（必填）、timeoutMs（默认 120000，最大 600000）、"
                    + "workdir（相对工作区根或会话工作目录）、run_in_background（后台执行，返回 job id）。"
                    + "先写 description 再写 command。"
                    + "输出上限 1 MB；命令默认需要审批（“完全权限”档会跳过，“默认权限”档在沙箱可用时自动执行）；"
                    + "沙箱内只能写工作区，写到工作区外会被系统拒绝；取消或超时会终止整个进程树；"
                    + "非零退出码会以 [exit code: N] 结尾。";
            }
        }

        public ToolRisk Risk
        {
            get { return ToolRisk.High; }
        }

        public bool RequiresApproval
        {
            get { return true; }
        }

        public ToolRiskAssessment AssessRisk(ToolCall call, ToolContext context)
        {
            string command;
            if (!TryReadCommand(call, out command))
            {
                return new ToolRiskAssessment(ToolRisk.High, "命令参数无法解析，按高风险处理。");
            }

            CommandRiskAssessment assessment = CommandRiskClassifier.Classify(command);
            return new ToolRiskAssessment(assessment.Risk, assessment.Reason);
        }

        public string GetAuditArguments(ToolCall call, ToolContext context)
        {
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call.ArgumentsJson);
                string command = arguments.GetRequiredString("command", MaxCommandLength);
                string description = arguments.GetOptionalString("description", string.Empty, MaxDescriptionLength);
                string workdir = arguments.GetOptionalString("workdir", ".", MaxPathLength);
                return "command=" + command
                    + "; description=" + description
                    + "; workdir=" + workdir;
            }
            catch (ToolArgumentException)
            {
                return "（参数无法解析）";
            }
        }

        public ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            CommandPlan plan = Prepare(call, context);

            // 与 DSH 的 pwsh 行一致：审批标题用 description（这条命令做什么），
            // 命令本身仍是等宽目标；没有 description 的旧调用退回“执行命令”。
            string description = (plan.DescriptionText ?? string.Empty)
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Trim();
            string summary = "PowerShell · 目录：" + plan.WorkingDirectoryDisplay
                + " · 超时：" + (plan.TimeoutMs / 1000).ToString(CultureInfo.InvariantCulture)
                + " 秒 · 输出上限 1 MB · 命令不可撤销";

            return new ToolApprovalPreview
            {
                Title = string.IsNullOrWhiteSpace(description)
                    ? "执行命令"
                    : Shorten(description, 80),
                Target = plan.Command,
                Summary = summary,
                CanApproveForSession = false,
                CanShowDiff = false,
                ScopeKey = null,
                StateToken = null
            };
        }

        public async Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            CommandPlan plan;
            try
            {
                plan = Prepare(call, context);
            }
            catch (ToolArgumentException exception)
            {
                return ToolResultFactory.InvalidArguments(call, exception);
            }
            catch (ToolPreparationException exception)
            {
                return ToolResult.Failure(call, exception.Status, exception.Code, exception.Message);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (context.ApprovalPreview == null)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "approval_state_missing",
                    "命令必须经过审批后才能执行。");
            }

            if (plan.Background)
            {
                if (_jobs == null)
                {
                    return ToolResult.Failure(
                        call,
                        ToolResultStatus.Failed,
                        "background_jobs_unavailable",
                        "当前组合没有后台任务注册表，不能后台执行。");
                }

                try
                {
                    BackgroundJobRegistry.BackgroundJob job = _jobs.Start(
                        context.SessionId,
                        plan.Command,
                        plan.WorkingDirectory,
                        plan.DescriptionText);
                    return ToolResult.Success(
                        call,
                        "started background job " + job.Id,
                        "后台任务 " + job.Id,
                        true,
                        false);
                }
                catch (Exception exception)
                {
                    return ToolResult.Failure(
                        call,
                        ToolResultStatus.Failed,
                        "launch_failed",
                        "无法启动后台任务：" + Shorten(exception.Message, 160));
                }
            }

            // “默认权限”档 + 沙箱可用：用受限令牌执行，越界写入由 OS 拒绝。
            if (ShouldSandbox(context))
            {
                return await ExecuteSandboxedAsync(call, plan, context, cancellationToken)
                    .ConfigureAwait(false);
            }

            Process process;
            try
            {
                process = StartProcess(plan);
            }
            catch (Exception exception) when (
                exception is IOException
                || exception is UnauthorizedAccessException
                || exception is InvalidOperationException
                || exception is System.ComponentModel.Win32Exception)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "launch_failed",
                    "无法启动命令进程：" + Shorten(exception.Message, 160));
            }

            var stopwatch = Stopwatch.StartNew();
            var budget = new OutputBudget(MaxOutputBytes);
            var stdout = new MemoryStream();
            var stderr = new MemoryStream();

            Task stdoutTask = CaptureAsync(process.StandardOutput.BaseStream, stdout, budget);
            Task stderrTask = CaptureAsync(process.StandardError.BaseStream, stderr, budget);

            ExitWaitResult wait = await WaitForExitAsync(
                process,
                plan.TimeoutMs,
                cancellationToken).ConfigureAwait(false);

            if (wait == ExitWaitResult.TimedOut || wait == ExitWaitResult.Cancelled)
            {
                ProcessTreeKiller.Kill(process);
            }

            // 进程退出/被杀后管道会关闭，读取线程读到 EOF 就收尾（见 WaitForReadersAsync）。
            await WaitForReadersAsync(stdoutTask, stderrTask, wait).ConfigureAwait(false);

            stopwatch.Stop();
            int exitCode = TryGetExitCode(process);
            DisposeQuietly(process);
            process = null;

            string output = FormatOutput(
                plan,
                stdout.ToArray(),
                stderr.ToArray(),
                exitCode,
                stopwatch.ElapsedMilliseconds,
                wait,
                budget);

            bool truncated = budget.Truncated;

            switch (wait)
            {
                case ExitWaitResult.TimedOut:
                    return FailureWithOutput(
                        call,
                        ToolResultStatus.Failed,
                        "command_timeout",
                        "命令超过 " + plan.TimeoutMs.ToString(CultureInfo.InvariantCulture)
                            + " 毫秒，进程树已终止。",
                        output,
                        truncated);

                case ExitWaitResult.Cancelled:
                    return FailureWithOutput(
                        call,
                        ToolResultStatus.Cancelled,
                        "cancelled",
                        "命令已取消，进程树已终止。",
                        output,
                        truncated);

                case ExitWaitResult.StartFailed:
                    return FailureWithOutput(
                        call,
                        ToolResultStatus.Failed,
                        "launch_failed",
                        "命令进程没有正常启动。",
                        output,
                        truncated);
            }

            if (exitCode != 0)
            {
                ToolResult failed = FailureWithOutput(
                    call,
                    ToolResultStatus.Failed,
                    "nonzero_exit",
                    "命令退出码 " + exitCode.ToString(CultureInfo.InvariantCulture) + "。",
                    output,
                    truncated);
                failed.Summary = BuildSummary(plan, exitCode);
                return failed;
            }

            return ToolResult.Success(
                call,
                output,
                BuildSummary(plan, exitCode),
                true,
                truncated);
        }

        private static ToolResult FailureWithOutput(
            ToolCall call,
            ToolResultStatus status,
            string code,
            string message,
            string output,
            bool truncated)
        {
            return new ToolResult
            {
                CallId = call == null ? null : call.Id,
                ToolName = call == null ? null : call.Name,
                Status = status,
                Content = output,
                ErrorCode = code,
                ErrorMessage = message,
                IsUntrusted = true,
                Truncated = truncated
            };
        }

        /// <summary>没有显式 workdir 时用会话工作目录；没有会话上下文时退回工作区根（"."）。</summary>
        private static string DefaultWorkdir(ToolContext context)
        {
            string current = context == null || context.WorkingDirectory == null
                ? null
                : context.WorkingDirectory.Current;
            return string.IsNullOrWhiteSpace(current) ? "." : current;
        }

        private static CommandPlan Prepare(ToolCall call, ToolContext context)
        {
            ToolArguments arguments;
            string command;
            string description;
            string workdir;
            int timeoutMs;
            bool background;
            try
            {
                arguments = ToolArguments.Parse(call.ArgumentsJson);
                command = arguments.GetRequiredString("command", MaxCommandLength);
                description = arguments.GetOptionalString(
                    "description",
                    string.Empty,
                    MaxDescriptionLength);
                workdir = arguments.GetOptionalString("workdir", DefaultWorkdir(context), MaxPathLength);
                timeoutMs = arguments.GetOptionalInt(
                    "timeoutMs",
                    DefaultTimeoutMs,
                    1,
                    MaxTimeoutMs);
                background = arguments.GetOptionalBool("run_in_background", false);
            }
            catch (ToolArgumentException exception)
            {
                throw new ToolPreparationException(
                    exception.Code,
                    exception.Message,
                    ToolResultStatus.InvalidArguments);
            }

            PathSandboxResult resolved = context.Sandbox.Resolve(
                workdir,
                PathAccessKind.Directory);
            if (!resolved.IsAllowed)
            {
                throw new ToolPreparationException(
                    ToolResultFactory.ToErrorCode(resolved.Status),
                    resolved.Detail);
            }

            string relative = context.Sandbox.ToRelativePath(resolved.NormalizedPath);
            return new CommandPlan
            {
                Command = command,
                DescriptionText = description == null ? string.Empty : description.Trim(),
                WorkingDirectory = resolved.NormalizedPath,
                WorkingDirectoryDisplay = ToolText.ToDisplayPath(relative),
                TimeoutMs = timeoutMs,
                Background = background
            };
        }

        private static Process StartProcess(CommandPlan plan)
        {
            var startInfo = new ProcessStartInfo
            {
                // 固定 Windows PowerShell：工具名沿用 DSH 的 pwsh，但不做 shell 方言切换。
                FileName = "powershell.exe",
                Arguments = "-NoLogo -NoProfile -NonInteractive -Command "
                    + QuoteCommandLineArgument(Utf8Prelude + plan.Command),
                WorkingDirectory = plan.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true
            };

            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            if (!process.Start())
            {
                throw new InvalidOperationException("命令进程没有启动。");
            }

            try
            {
                // 命令不等待输入；关掉 stdin，避免命令等待输入导致挂起。
                process.StandardInput.Close();
            }
            catch (Exception exception) when (
                exception is IOException
                || exception is InvalidOperationException
                || exception is ObjectDisposedException)
            {
            }

            return process;
        }

        /// <summary>
        /// 这次调用会不会被限制在工作区内执行。调度器只据此决定“默认权限”档要不要弹审批，
        /// 所以必须与 <see cref="ExecuteAsync"/> 里的分支判断保持一致：
        /// 后台任务不在沙箱里跑、完全权限档不用沙箱、沙箱不可用都算“不受限”。
        /// </summary>
        public bool IsConfinedToWorkspace(ToolCall call, ToolContext context)
        {
            if (!ShouldSandbox(context))
            {
                return false;
            }

            CommandPlan plan;
            try
            {
                plan = Prepare(call, context);
            }
            catch (ToolArgumentException)
            {
                return false;
            }
            catch (ToolPreparationException)
            {
                return false;
            }

            return !plan.Background;
        }

        /// <summary>当前这次执行是否走沙箱：仅“默认权限”档、非后台任务、沙箱确实可用。</summary>
        private static bool ShouldSandbox(ToolContext context)
        {
            if (context == null || context.CommandSandbox == null || !context.CommandSandbox.IsAvailable)
            {
                return false;
            }

            return ResolvePermissionMode(context) == PermissionMode.WorkspaceWrite;
        }

        /// <summary>与调度器同源的权限档位读取：优先实时 provider，读不到退回快照。</summary>
        private static PermissionMode ResolvePermissionMode(ToolContext context)
        {
            Func<PermissionMode> provider = context.PermissionModeProvider;
            if (provider != null)
            {
                try
                {
                    return PermissionPolicy.Normalize(provider());
                }
                catch (Exception)
                {
                }
            }

            return PermissionPolicy.Normalize(context.PermissionMode);
        }

        /// <summary>沙箱内的执行路径：与普通路径共用输出格式、超时与进程树清理。</summary>
        private static async Task<ToolResult> ExecuteSandboxedAsync(
            ToolCall call,
            CommandPlan plan,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            var sandboxCommand = new SandboxCommand
            {
                FileName = "powershell.exe",
                Arguments = "-NoLogo -NoProfile -NonInteractive -Command "
                    + QuoteCommandLineArgument(Utf8Prelude + plan.Command),
                WorkingDirectory = plan.WorkingDirectory,
                TempDirectory = GetSandboxTempDirectory(context)
            };

            ISandboxedProcess process;
            try
            {
                process = context.CommandSandbox.Start(sandboxCommand);
            }
            catch (Exception exception) when (
                exception is InvalidOperationException
                || exception is System.ComponentModel.Win32Exception
                || exception is IOException)
            {
                // 沙箱启动失败不能回退成“完整令牌执行”：自动放行是基于“已被限制”的前提给的。
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "sandbox_unavailable",
                    "命令沙箱启动失败，命令没有执行：" + Shorten(exception.Message, 200));
            }

            var stopwatch = Stopwatch.StartNew();
            var budget = new OutputBudget(MaxOutputBytes);
            var stdout = new MemoryStream();
            var stderr = new MemoryStream();

            Task stdoutTask = CaptureAsync(process.StandardOutput, stdout, budget);
            Task stderrTask = CaptureAsync(process.StandardError, stderr, budget);

            ExitWaitResult wait = await WaitForSandboxedExitAsync(
                process,
                plan.TimeoutMs,
                cancellationToken).ConfigureAwait(false);

            if (wait == ExitWaitResult.TimedOut || wait == ExitWaitResult.Cancelled)
            {
                process.Kill();
            }

            await WaitForReadersAsync(stdoutTask, stderrTask, wait).ConfigureAwait(false);

            stopwatch.Stop();
            int exitCode = process.HasExited ? process.ExitCode : -1;
            process.Dispose();

            string output = FormatOutput(
                plan,
                stdout.ToArray(),
                stderr.ToArray(),
                exitCode,
                stopwatch.ElapsedMilliseconds,
                wait,
                budget,
                true);

            bool truncated = budget.Truncated;

            switch (wait)
            {
                case ExitWaitResult.TimedOut:
                    return FailureWithOutput(
                        call,
                        ToolResultStatus.Failed,
                        "command_timeout",
                        "命令超过 " + plan.TimeoutMs.ToString(CultureInfo.InvariantCulture)
                            + " 毫秒，进程树已终止。",
                        output,
                        truncated);

                case ExitWaitResult.Cancelled:
                    return FailureWithOutput(
                        call,
                        ToolResultStatus.Cancelled,
                        "cancelled",
                        "命令已取消，进程树已终止。",
                        output,
                        truncated);

                case ExitWaitResult.StartFailed:
                    return FailureWithOutput(
                        call,
                        ToolResultStatus.Failed,
                        "launch_failed",
                        "命令进程没有正常启动。",
                        output,
                        truncated);
            }

            if (exitCode != 0)
            {
                ToolResult failed = FailureWithOutput(
                    call,
                    ToolResultStatus.Failed,
                    "nonzero_exit",
                    "命令退出码 " + exitCode.ToString(CultureInfo.InvariantCulture) + "。",
                    output,
                    truncated);
                failed.Summary = BuildSummary(plan, exitCode) + " · 沙箱";
                return failed;
            }

            return ToolResult.Success(
                call,
                output,
                BuildSummary(plan, exitCode) + " · 沙箱",
                true,
                truncated);
        }

        /// <summary>沙箱子进程的临时目录：工作区内的 <c>.miaowu\cache\sandbox-temp</c>。</summary>
        private static string GetSandboxTempDirectory(ToolContext context)
        {
            if (context == null || string.IsNullOrWhiteSpace(context.WorkspaceRoot))
            {
                return null;
            }

            try
            {
                return System.IO.Path.Combine(
                    MiaoWu.Core.Conversations.AgentWorkspaceLayout.GetCacheDirectory(context.WorkspaceRoot),
                    "sandbox-temp");
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static async Task<ExitWaitResult> WaitForSandboxedExitAsync(
            ISandboxedProcess process,
            int timeoutMs,
            CancellationToken cancellationToken)
        {
            Task<int> exitTask = process.WaitForExitAsync(cancellationToken);
            Task timeoutTask = Task.Delay(timeoutMs);
            Task cancelTask = cancellationToken.CanBeCanceled
                ? Task.Delay(Timeout.Infinite, cancellationToken)
                : new TaskCompletionSource<bool>().Task;

            Task completed = await Task.WhenAny(exitTask, timeoutTask, cancelTask).ConfigureAwait(false);
            if (completed == exitTask)
            {
                return ExitWaitResult.Exited;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return ExitWaitResult.Cancelled;
            }

            return ExitWaitResult.TimedOut;
        }

        /// <summary>
        /// 把命令文本包成一个 CreateProcess 参数：引号与反斜杠按 CommandLineToArgvW 的规则转义，
        /// 让 powershell.exe 收到的 -Command 值就是原文。
        /// </summary>
        private static string QuoteCommandLineArgument(string argument)
        {
            var builder = new StringBuilder(argument.Length + 8);
            builder.Append('"');

            int backslashes = 0;
            for (int i = 0; i < argument.Length; i++)
            {
                char current = argument[i];
                if (current == '\\')
                {
                    backslashes++;
                    continue;
                }

                if (current == '"')
                {
                    builder.Append('\\', backslashes * 2 + 1);
                    builder.Append('"');
                    backslashes = 0;
                    continue;
                }

                if (backslashes > 0)
                {
                    builder.Append('\\', backslashes);
                    backslashes = 0;
                }

                builder.Append(current);
            }

            if (backslashes > 0)
            {
                builder.Append('\\', backslashes * 2);
            }

            builder.Append('"');
            return builder.ToString();
        }

        private static async Task<ExitWaitResult> WaitForExitAsync(
            Process process,
            int timeoutMs,
            CancellationToken cancellationToken)
        {
            var exitSource = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            try
            {
                process.Exited += (sender, args) => exitSource.TrySetResult(true);
                if (process.HasExited)
                {
                    exitSource.TrySetResult(true);
                }

                Task timeoutTask = Task.Delay(timeoutMs);
                Task cancelTask = cancellationToken.CanBeCanceled
                    ? Task.Delay(Timeout.Infinite, cancellationToken)
                    : new TaskCompletionSource<bool>().Task;

                Task completed = await Task.WhenAny(
                    exitSource.Task,
                    timeoutTask,
                    cancelTask).ConfigureAwait(false);

                if (completed == exitSource.Task)
                {
                    return ExitWaitResult.Exited;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return ExitWaitResult.Cancelled;
                }

                return ExitWaitResult.TimedOut;
            }
            catch (InvalidOperationException)
            {
                return ExitWaitResult.StartFailed;
            }
        }

        /// <summary>
        /// 起一条专用后台线程读一路管道，读到 EOF 结束。
        /// 不用线程池：.NET Framework 上管道（<see cref="FileStream"/>，useAsync=false）的
        /// <c>ReadAsync</c> 会退化成池线程里的一次阻塞 <c>Read</c>，池被占满时进程已经退出、
        /// 数据也早就在管道缓冲里，最后一次读却排不上队——收尾窗口一到就丢掉最后一段输出
        /// （满负载下偶发的「stderr 整段消失」就是这么来的）。专用线程只阻塞在 Read 上，
        /// 不参与池排队，进程退出后立刻读到 EOF。
        /// </summary>
        private static Task CaptureAsync(Stream stream, MemoryStream sink, OutputBudget budget)
        {
            var completion = new TaskCompletionSource<object>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            var thread = new Thread(() =>
            {
                try
                {
                    CaptureLoop(stream, sink, budget);
                }
                finally
                {
                    completion.TrySetResult(null);
                }
            })
            {
                IsBackground = true,
                Name = "MiaoWu.PipeReader"
            };

            try
            {
                thread.Start();
            }
            catch (Exception exception) when (
                exception is OutOfMemoryException || exception is ThreadStateException)
            {
                // 起不了线程时按“这一路没有输出”收尾，不能让整条命令结果失效。
                completion.TrySetResult(null);
            }

            return completion.Task;
        }

        private static void CaptureLoop(Stream stream, MemoryStream sink, OutputBudget budget)
        {
            var buffer = new byte[8192];
            try
            {
                while (true)
                {
                    int read = stream.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        break;
                    }

                    int take = budget.Reserve(read);
                    if (take > 0)
                    {
                        sink.Write(buffer, 0, take);
                    }
                }
            }
            catch (Exception exception) when (
                exception is IOException
                || exception is ObjectDisposedException
                || exception is InvalidOperationException)
            {
                // 进程被杀后管道关闭是正常路径。
            }
        }

        /// <summary>
        /// 进程退出后等读取线程收尾：正常路径读到 EOF 就是几十毫秒的事。
        /// 上限只用于「子进程继承了管道写端、读线程永远等不到 EOF」这种极端情形，
        /// 到点就不再等，已经读到的输出照常返回；被杀 / 取消的路径写端可能还被幸存进程持有，
        /// 所以给的窗口更短。
        /// </summary>
        private static async Task WaitForReadersAsync(Task stdoutTask, Task stderrTask, ExitWaitResult wait)
        {
            bool killed = wait == ExitWaitResult.TimedOut || wait == ExitWaitResult.Cancelled;
            int limitMs = killed ? KilledReaderDrainMs : GracefulReaderDrainMs;
            Task all = Task.WhenAll(stdoutTask, stderrTask);
            await Task.WhenAny(all, Task.Delay(limitMs)).ConfigureAwait(false);
        }

        private static int TryGetExitCode(Process process)
        {
            try
            {
                if (process.HasExited)
                {
                    return process.ExitCode;
                }
            }
            catch (InvalidOperationException)
            {
            }

            return -1;
        }

        private static string FormatOutput(
            CommandPlan plan,
            byte[] stdoutBytes,
            byte[] stderrBytes,
            int exitCode,
            long elapsedMilliseconds,
            ExitWaitResult wait,
            OutputBudget budget,
            bool confined = false)
        {
            string stdoutText = ConsoleOutputDecoder.Decode(stdoutBytes);
            string stderrText = ConsoleOutputDecoder.Decode(stderrBytes);

            var builder = new StringBuilder();
            builder.Append("命令：").Append(plan.Command).Append('\n');
            builder.Append("PowerShell · ")
                .Append(confined ? "受限沙箱（只能写工作区）" : "完整令牌（未进沙箱）")
                .Append(" · 目录：").Append(plan.WorkingDirectoryDisplay)
                .Append(" · 耗时：")
                .Append((elapsedMilliseconds / 1000.0).ToString("F1", CultureInfo.InvariantCulture))
                .Append("s · 退出码：");

            if (wait == ExitWaitResult.TimedOut)
            {
                builder.Append("超时");
            }
            else if (wait == ExitWaitResult.Cancelled)
            {
                builder.Append("已取消");
            }
            else
            {
                builder.Append(exitCode.ToString(CultureInfo.InvariantCulture));
            }

            builder.Append('\n');

            if (stdoutText.Length > 0)
            {
                builder.Append("[stdout]\n").Append(stdoutText);
                if (!stdoutText.EndsWith("\n", StringComparison.Ordinal))
                {
                    builder.Append('\n');
                }
            }

            if (stderrText.Length > 0)
            {
                builder.Append("[stderr]\n").Append(stderrText);
                if (!stderrText.EndsWith("\n", StringComparison.Ordinal))
                {
                    builder.Append('\n');
                }
            }

            if (stdoutText.Length == 0 && stderrText.Length == 0)
            {
                builder.Append("（没有输出）\n");
            }

            if (budget.Truncated)
            {
                builder.Append("（输出超过 1 MB，已截断）\n");
            }

            if (wait == ExitWaitResult.Exited && exitCode != 0)
            {
                builder.Append("[exit code: ")
                    .Append(exitCode.ToString(CultureInfo.InvariantCulture))
                    .Append("]\n");
            }

            return builder.ToString();
        }

        private static string BuildSummary(CommandPlan plan, int exitCode)
        {
            return "PowerShell · " + plan.WorkingDirectoryDisplay
                + " · 退出码 " + exitCode.ToString(CultureInfo.InvariantCulture);
        }

        private static bool TryReadCommand(ToolCall call, out string command)
        {
            command = null;
            if (call == null || string.IsNullOrWhiteSpace(call.ArgumentsJson))
            {
                return false;
            }

            try
            {
                ToolArguments arguments = ToolArguments.Parse(call.ArgumentsJson);
                command = arguments.GetRequiredString("command", MaxCommandLength);
                return true;
            }
            catch (ToolArgumentException)
            {
                return false;
            }
        }

        private static void DisposeQuietly(Process process)
        {
            if (process == null)
            {
                return;
            }

            try
            {
                process.Dispose();
            }
            catch (Exception)
            {
            }
        }

        private static string Shorten(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            return text.Length <= maxLength ? text : text.Substring(0, maxLength) + "…";
        }

        private enum ExitWaitResult
        {
            Exited,
            TimedOut,
            Cancelled,
            StartFailed
        }

        private sealed class CommandPlan
        {
            public string Command;
            public string DescriptionText;
            public string WorkingDirectory;
            public string WorkingDirectoryDisplay;
            public int TimeoutMs;
            public bool Background;
        }

        /// <summary>stdout + stderr 共享一个字节预算；超出后继续读但丢弃，避免管道阻塞。</summary>
        private sealed class OutputBudget
        {
            private readonly object _gate = new object();
            private int _remaining;

            public OutputBudget(int totalBytes)
            {
                _remaining = totalBytes;
            }

            public bool Truncated { get; private set; }

            public int Reserve(int requested)
            {
                lock (_gate)
                {
                    if (_remaining <= 0)
                    {
                        Truncated = true;
                        return 0;
                    }

                    if (requested <= _remaining)
                    {
                        _remaining -= requested;
                        return requested;
                    }

                    int take = _remaining;
                    _remaining = 0;
                    Truncated = true;
                    return take;
                }
            }
        }
    }

    /// <summary>
    /// 把控制台原始字节解码为文本：与 DSH 的 <c>subprocess-local</c> 一致，
    /// 一律按 UTF-8（非严格，坏字节 → U+FFFD），不做 BOM / UTF-16 / OEM 猜测。
    /// PowerShell 启动前已把输出代码页固定为无 BOM UTF-8。
    /// </summary>
    public static class ConsoleOutputDecoder
    {
        public static string Decode(byte[] bytes)
        {
            return bytes == null || bytes.Length == 0
                ? string.Empty
                : TextEncodings.Utf8.GetString(bytes);
        }
    }

    /// <summary>杀掉整个进程树：优先 taskkill /T /F，失败再退到 Process.Kill。</summary>
    internal static class ProcessTreeKiller
    {
        public static void Kill(Process process)
        {
            if (process == null)
            {
                return;
            }

            try
            {
                if (process.HasExited)
                {
                    return;
                }
            }
            catch (InvalidOperationException)
            {
                return;
            }

            int pid = 0;
            try
            {
                pid = process.Id;
            }
            catch (InvalidOperationException)
            {
            }

            if (pid > 0)
            {
                try
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = "taskkill.exe",
                        Arguments = "/PID " + pid.ToString(CultureInfo.InvariantCulture) + " /T /F",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };

                    using (Process killer = Process.Start(startInfo))
                    {
                        if (killer != null)
                        {
                            killer.WaitForExit(3000);
                        }
                    }
                }
                catch (Exception exception) when (
                    exception is IOException
                    || exception is System.ComponentModel.Win32Exception
                    || exception is InvalidOperationException)
                {
                    // 继续走 Process.Kill 兜底。
                }
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }

            try
            {
                process.WaitForExit(3000);
            }
            catch (InvalidOperationException)
            {
            }
        }
    }
}
