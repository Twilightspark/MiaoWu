using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using MiaoWu.Core.Agents.Tools;

namespace MiaoWu.Infrastructure.Sandbox
{
    /// <summary>
    /// 受限令牌下的子进程：管道捕获 stdout / stderr，放在 kill-on-close 的 Job 里，
    /// 句柄释放即终止整棵进程树。
    /// </summary>
    /// <remarks>
    /// 不能用 <see cref="System.Diagnostics.Process"/>：它没有“用指定令牌启动”的入口，
    /// 所以这里直接走 <c>CreateProcessAsUserW</c> + 匿名管道。读端在父进程里，
    /// 写端交给子进程，父进程启动后立刻关掉自己的写端副本。
    /// </remarks>
    internal sealed class SandboxedProcess : ISandboxedProcess
    {
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint OpenExisting = 3;

        private readonly IntPtr _processHandle;
        private readonly IntPtr _threadHandle;
        private readonly IntPtr _jobHandle;
        private readonly SafeFileHandle _stdoutHandle;
        private readonly SafeFileHandle _stderrHandle;
        private Task<int> _waitTask;
        private int _exitCode = -1;
        private bool _hasExited;
        private bool _disposed;

        private SandboxedProcess(
            IntPtr processHandle,
            IntPtr threadHandle,
            IntPtr jobHandle,
            int processId,
            SafeFileHandle stdoutHandle,
            SafeFileHandle stderrHandle)
        {
            _processHandle = processHandle;
            _threadHandle = threadHandle;
            _jobHandle = jobHandle;
            Id = processId;
            _stdoutHandle = stdoutHandle;
            _stderrHandle = stderrHandle;
            StandardOutput = new FileStream(stdoutHandle, FileAccess.Read, 8192, false);
            StandardError = new FileStream(stderrHandle, FileAccess.Read, 8192, false);
        }

        public int Id { get; }

        public Stream StandardOutput { get; }

        public Stream StandardError { get; }

        public bool HasExited
        {
            get { return _hasExited; }
        }

        public int ExitCode
        {
            get { return _hasExited ? _exitCode : -1; }
        }

        /// <summary>用受限令牌启动；任何一步失败都抛 <see cref="SandboxNativeException"/>。</summary>
        public static SandboxedProcess Start(RestrictedToken token, SandboxCommand command)
        {
            if (token == null)
            {
                throw new ArgumentNullException(nameof(token));
            }

            if (command == null || string.IsNullOrWhiteSpace(command.FileName))
            {
                throw new ArgumentException("缺少可执行文件。", nameof(command));
            }

            IntPtr stdoutRead = IntPtr.Zero;
            IntPtr stdoutWrite = IntPtr.Zero;
            IntPtr stderrRead = IntPtr.Zero;
            IntPtr stderrWrite = IntPtr.Zero;
            IntPtr stdinHandle = IntPtr.Zero;
            IntPtr environment = IntPtr.Zero;
            IntPtr job = IntPtr.Zero;
            NativeMethods.ProcessInformation info = default(NativeMethods.ProcessInformation);

            try
            {
                CreateInheritablePipe(out stdoutRead, out stdoutWrite, "创建标准输出管道");
                CreateInheritablePipe(out stderrRead, out stderrWrite, "创建标准错误管道");
                stdinHandle = OpenNullDevice();

                var startup = new NativeMethods.StartupInfo
                {
                    Size = Marshal.SizeOf(typeof(NativeMethods.StartupInfo)),
                    Flags = (int)SandboxNative.StartfUseStdHandles,
                    StdInput = stdinHandle,
                    StdOutput = stdoutWrite,
                    StdError = stderrWrite
                };

                var entries = SandboxEnvironment.BuildEntries(command.TempDirectory);
                environment = SandboxEnvironment.AllocateBlock(entries);

                var commandLine = new StringBuilder(
                    "\"" + command.FileName + "\" "
                    + (command.Arguments ?? string.Empty));

                bool created = NativeMethods.CreateProcessAsUserW(
                    token.Handle,
                    null,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    true,
                    SandboxNative.CreateNoWindow | SandboxNative.CreateUnicodeEnvironment,
                    environment,
                    command.WorkingDirectory,
                    ref startup,
                    out info);

                if (!created || info.Process == IntPtr.Zero)
                {
                    throw new SandboxNativeException(
                        "CreateProcessAsUserW",
                        Marshal.GetLastWin32Error(),
                        "在受限令牌下启动命令");
                }

                job = TryCreateKillOnCloseJob(info.Process);

                // 父进程不再需要子进程那一侧的句柄。
                CloseQuietly(ref stdoutWrite);
                CloseQuietly(ref stderrWrite);
                CloseQuietly(ref stdinHandle);

                var stdoutHandle = new SafeFileHandle(stdoutRead, true);
                var stderrHandle = new SafeFileHandle(stderrRead, true);
                stdoutRead = IntPtr.Zero;
                stderrRead = IntPtr.Zero;

                return new SandboxedProcess(
                    info.Process,
                    info.Thread,
                    job,
                    info.ProcessId,
                    stdoutHandle,
                    stderrHandle);
            }
            catch
            {
                CloseQuietly(ref stdoutRead);
                CloseQuietly(ref stdoutWrite);
                CloseQuietly(ref stderrRead);
                CloseQuietly(ref stderrWrite);
                CloseQuietly(ref stdinHandle);
                if (job != IntPtr.Zero)
                {
                    NativeMethods.CloseHandle(job);
                }

                if (info.Process != IntPtr.Zero)
                {
                    NativeMethods.TerminateProcess(info.Process, 1);
                    NativeMethods.CloseHandle(info.Process);
                }

                if (info.Thread != IntPtr.Zero)
                {
                    NativeMethods.CloseHandle(info.Thread);
                }

                throw;
            }
            finally
            {
                if (environment != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(environment);
                }
            }
        }

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken)
        {
            if (_waitTask == null)
            {
                _waitTask = Task.Run(() =>
                {
                    NativeMethods.WaitForSingleObject(_processHandle, SandboxNative.Infinite);
                    uint code;
                    if (NativeMethods.GetExitCodeProcess(_processHandle, out code))
                    {
                        _exitCode = unchecked((int)code);
                    }

                    _hasExited = true;
                    return _exitCode;
                });
            }

            if (!cancellationToken.CanBeCanceled)
            {
                return _waitTask;
            }

            return WaitWithCancellationAsync(_waitTask, cancellationToken);
        }

        private async Task<int> WaitWithCancellationAsync(Task<int> wait, CancellationToken cancellationToken)
        {
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
            {
                Task completed = await Task.WhenAny(wait, cancelled.Task).ConfigureAwait(false);
                if (completed != wait)
                {
                    return _hasExited ? _exitCode : -1;
                }
            }

            return await wait.ConfigureAwait(false);
        }

        /// <summary>终止整棵进程树：优先 Job（含子进程），没有 Job 时退回 TerminateProcess。</summary>
        public void Kill()
        {
            if (_jobHandle != IntPtr.Zero)
            {
                NativeMethods.TerminateJobObject(_jobHandle, 1);
                return;
            }

            if (!_hasExited && _processHandle != IntPtr.Zero)
            {
                NativeMethods.TerminateProcess(_processHandle, 1);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            try
            {
                if (!_hasExited)
                {
                    Kill();
                }
            }
            catch (Exception)
            {
            }

            if (_jobHandle != IntPtr.Zero)
            {
                // Kill-on-close：即使前面漏杀，关掉 Job 也会带走整棵树。
                NativeMethods.CloseHandle(_jobHandle);
            }

            if (_processHandle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_processHandle);
            }

            if (_threadHandle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_threadHandle);
            }

            try
            {
                StandardOutput.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                StandardError.Dispose();
            }
            catch (Exception)
            {
            }
        }

        private static IntPtr TryCreateKillOnCloseJob(IntPtr process)
        {
            IntPtr job = NativeMethods.CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            try
            {
                var info = new NativeMethods.JobExtendedLimitInformation();
                info.BasicLimitInformation.LimitFlags = SandboxNative.JobObjectLimitKillOnJobClose;
                int size = Marshal.SizeOf(typeof(NativeMethods.JobExtendedLimitInformation));
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, buffer, false);
                    if (!NativeMethods.SetInformationJobObject(
                        job,
                        SandboxNative.JobObjectExtendedLimitInformation,
                        buffer,
                        (uint)size))
                    {
                        NativeMethods.CloseHandle(job);
                        return IntPtr.Zero;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }

                if (!NativeMethods.AssignProcessToJobObject(job, process))
                {
                    NativeMethods.CloseHandle(job);
                    return IntPtr.Zero;
                }

                return job;
            }
            catch (Exception)
            {
                NativeMethods.CloseHandle(job);
                return IntPtr.Zero;
            }
        }

        private static void CreateInheritablePipe(out IntPtr read, out IntPtr write, string what)
        {
            var attributes = new NativeMethods.SecurityAttributes
            {
                Length = Marshal.SizeOf(typeof(NativeMethods.SecurityAttributes)),
                InheritHandle = 1,
                SecurityDescriptor = IntPtr.Zero
            };

            if (!NativeMethods.CreatePipe(out read, out write, ref attributes, 0))
            {
                throw new SandboxNativeException("CreatePipe", Marshal.GetLastWin32Error(), what);
            }

            // 只有写端需要被子进程继承；读端留在父进程，否则子进程退出后管道不会关闭。
            NativeMethods.SetHandleInformation(read, SandboxNative.HandleFlagInherit, 0);
        }

        private static IntPtr OpenNullDevice()
        {
            var attributes = new NativeMethods.SecurityAttributes
            {
                Length = Marshal.SizeOf(typeof(NativeMethods.SecurityAttributes)),
                InheritHandle = 1,
                SecurityDescriptor = IntPtr.Zero
            };

            IntPtr handle = NativeMethods.CreateFileW(
                "NUL",
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                ref attributes,
                OpenExisting,
                0,
                IntPtr.Zero);

            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                throw new SandboxNativeException(
                    "CreateFileW",
                    Marshal.GetLastWin32Error(),
                    "打开 NUL 设备作为标准输入");
            }

            return handle;
        }

        private static void CloseQuietly(ref IntPtr handle)
        {
            if (handle == IntPtr.Zero)
            {
                return;
            }

            NativeMethods.CloseHandle(handle);
            handle = IntPtr.Zero;
        }
    }
}
