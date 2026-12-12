using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.ComputerUse;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.Infrastructure.ComputerUse
{
    /// <summary>
    /// helper 的 stdio JSON-RPC 客户端：每行一个请求 / 响应，所有调用串行。
    /// 超时或进程退出就杀掉 helper，下一次调用重新启动——UIA 卡死不能拖住主进程。
    /// </summary>
    public sealed class ComputerUseClient : IDisposable
    {
        private readonly string _executablePath;
        private readonly Action<string> _log;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private Process _process;
        private StreamWriter _input;
        private StreamReader _output;
        private int _sequence;
        private bool _disposed;

        public ComputerUseClient(string executablePath, Action<string> log)
        {
            _executablePath = executablePath ?? string.Empty;
            _log = log;
        }

        public string ExecutablePath
        {
            get { return _executablePath; }
        }

        public bool IsRunning
        {
            get
            {
                try
                {
                    return _process != null && !_process.HasExited;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <summary>发一个请求；helper 未启动时先启动。超时会杀掉 helper 并抛 cu_timeout。</summary>
        public async Task<JsonValue> CallAsync(
            string method,
            JsonValue parameters,
            int timeoutMs,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(_executablePath) || !File.Exists(_executablePath))
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.HelperMissing,
                    "找不到电脑操作 helper：" + _executablePath);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw new ComputerUseException(ComputerUseErrorCodes.Cancelled, "操作已取消。");
            }

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureStarted();
                int id = Interlocked.Increment(ref _sequence);
                JsonValue request = JsonValue.NewObject();
                request["id"] = JsonValue.From(id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                request["method"] = JsonValue.From(method ?? string.Empty);
                request["params"] = parameters ?? JsonValue.NewObject();

                try
                {
                    _input.WriteLine(JsonWriter.Write(request));
                    _input.Flush();
                }
                catch (Exception exception)
                {
                    ResetProcess();
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.HelperLost,
                        "helper 写入失败：" + exception.Message);
                }

                string line;
                try
                {
                    line = await ReadLineAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
                }
                catch (ComputerUseException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    ResetProcess();
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.HelperLost,
                        "helper 读取失败：" + exception.Message);
                }

                if (line == null)
                {
                    ResetProcess();
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.HelperLost,
                        "helper 没有返回结果（进程已退出）。");
                }

                JsonValue response;
                try
                {
                    response = JsonParser.Parse(line);
                }
                catch (Exception exception)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.HelperLost,
                        "helper 返回了无法解析的 JSON：" + exception.Message);
                }

                if (response == null || !Bool(response, "ok", false))
                {
                    JsonValue error = response == null ? null : response.Get("error");
                    string code = error == null ? ComputerUseErrorCodes.HelperLost : Text(error, "code");
                    string message = error == null ? "helper 调用失败。" : Text(error, "message");
                    throw new ComputerUseException(
                        string.IsNullOrWhiteSpace(code) ? ComputerUseErrorCodes.HelperLost : code,
                        string.IsNullOrWhiteSpace(message) ? "helper 调用失败。" : message);
                }

                return response.Get("result") ?? JsonValue.NewObject();
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<string> ReadLineAsync(int timeoutMs, CancellationToken cancellationToken)
        {
            Task<string> read = _output.ReadLineAsync();
            Task delay = Task.Delay(timeoutMs <= 0 ? 15000 : timeoutMs, cancellationToken);
            Task completed = await Task.WhenAny(read, delay).ConfigureAwait(false);
            if (!ReferenceEquals(completed, read))
            {
                ResetProcess();
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new ComputerUseException(ComputerUseErrorCodes.Cancelled, "操作已取消。");
                }

                throw new ComputerUseException(
                    ComputerUseErrorCodes.Timeout,
                    "helper 在 " + timeoutMs + " ms 内没有返回；已重启，请重新观察，不要重放输入。");
            }

            return await read.ConfigureAwait(false);
        }

        private void EnsureStarted()
        {
            if (IsRunning)
            {
                return;
            }

            ResetProcess();
            var startInfo = new ProcessStartInfo(_executablePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
                WorkingDirectory = Path.GetDirectoryName(_executablePath) ?? AppDomain.CurrentDomain.BaseDirectory
            };

            Process process;
            try
            {
                process = Process.Start(startInfo);
            }
            catch (Exception exception)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.HelperMissing,
                    "helper 启动失败：" + exception.Message);
            }

            if (process == null)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.HelperMissing,
                    "helper 启动失败：系统没有返回进程。");
            }

            _process = process;
            _input = process.StandardInput;
            _input.AutoFlush = true;
            _output = process.StandardOutput;
            _input.WriteLine();
            _input.Flush();

            Process worker = process;
            Task.Run(async () =>
            {
                try
                {
                    string line;
                    while ((line = await worker.StandardError.ReadLineAsync().ConfigureAwait(false)) != null)
                    {
                        if (_log != null && !string.IsNullOrWhiteSpace(line))
                        {
                            _log("computer-use.helper: " + line);
                        }
                    }
                }
                catch (Exception)
                {
                }
            });
        }

        private void ResetProcess()
        {
            Process process = _process;
            _process = null;
            _input = null;
            _output = null;
            if (process == null)
            {
                return;
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit(1500);
                }
            }
            catch (Exception)
            {
            }

            try
            {
                process.Dispose();
            }
            catch (Exception)
            {
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ResetProcess();
            _gate.Dispose();
        }

        private static string Text(JsonValue parent, string key)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            return value == null ? null : value.AsString(null);
        }

        private static bool Bool(JsonValue parent, string key, bool fallback)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            return value == null ? fallback : value.AsBoolean(fallback);
        }
    }
}
