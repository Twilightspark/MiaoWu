using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Resources;
using MiaoWu.App.Services;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Workspaces;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Sandbox;
using MiaoWu.Infrastructure.Tools;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 右栏「新建终端」：命令面板，不是交互式 shell。每条命令都交给
    /// <see cref="AgentToolDispatcher"/>，因此仍走权限档位、审批与工作区命令沙箱，
    /// 输出只追加到本页签里。
    /// </summary>
    public sealed class TerminalDocumentViewModel : DocumentContentViewModel
    {
        private const int MaxLines = 800;

        private readonly AppServices _services;
        private readonly Func<Workspace> _workspaceProvider;
        private readonly Func<string> _sessionIdProvider;
        private readonly Func<PermissionMode> _permissionProvider;
        private readonly string _fallbackSessionId;
        private readonly Dispatcher _dispatcher;
        private readonly List<string> _history = new List<string>();

        private CancellationTokenSource _runCancellation;
        private string _commandText = string.Empty;
        private string _statusText = Strings.TerminalReady;
        private string _promptText = "PS>";
        private string _promptToolTip = "PS>";
        private int _historyIndex;
        private string _historyDraft = string.Empty;
        private bool _isRunning;

        public TerminalDocumentViewModel(
            AppServices services,
            Func<Workspace> workspaceProvider,
            Func<string> sessionIdProvider,
            Func<PermissionMode> permissionProvider)
        {
            _services = services;
            _workspaceProvider = workspaceProvider;
            _sessionIdProvider = sessionIdProvider;
            _permissionProvider = permissionProvider;
            _fallbackSessionId = "terminal-" + Guid.NewGuid().ToString("N");
            _dispatcher = Application.Current != null
                ? Application.Current.Dispatcher
                : Dispatcher.CurrentDispatcher;

            Lines = new ObservableCollection<TerminalLineViewModel>();
            RunCommand = new RelayCommand(RunFromInput, CanRun);
            StopCommand = new RelayCommand(Stop, () => _isRunning);
            ClearCommand = new RelayCommand(Clear);
            MetaText = Strings.TerminalTitle;

            ResetHeader();
            if (_services == null)
            {
                Append(Strings.TerminalUnavailable, TerminalLineKind.Error);
                StatusText = Strings.TerminalUnavailable;
            }
            else if (CurrentWorkspace() == null)
            {
                Append(Strings.TerminalNoWorkspace, TerminalLineKind.Meta);
            }
        }

        public ObservableCollection<TerminalLineViewModel> Lines { get; }

        public bool HasOutput
        {
            get { return Lines.Count > 0; }
        }

        public RelayCommand RunCommand { get; }

        public RelayCommand StopCommand { get; }

        public RelayCommand ClearCommand { get; }

        public string CommandText
        {
            get { return _commandText; }
            set
            {
                if (SetProperty(ref _commandText, value ?? string.Empty))
                {
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public bool IsRunning
        {
            get { return _isRunning; }
            private set
            {
                if (SetProperty(ref _isRunning, value))
                {
                    OnPropertyChanged(nameof(IsIdle));
                    OnPropertyChanged(nameof(StatusText));
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public bool IsIdle
        {
            get { return !_isRunning; }
        }

        public string StatusText
        {
            get { return _isRunning ? Strings.TerminalRunning : _statusText; }
            private set
            {
                _statusText = value ?? string.Empty;
                OnPropertyChanged();
            }
        }

        /// <summary>命令行提示符，形如 <c>PS C:\work&gt;</c>；长路径压成 <c>D:\…\workspace</c>，完整路径在 tooltip。</summary>
        public string PromptText
        {
            get { return _promptText; }
            private set { SetProperty(ref _promptText, value); }
        }

        public string PromptToolTip
        {
            get { return _promptToolTip; }
            private set { SetProperty(ref _promptToolTip, value); }
        }

        /// <summary>↑ / ↓ 在本次页签的命令历史里移动；历史只留在内存。</summary>
        public void PreviousCommand()
        {
            if (_history.Count == 0)
            {
                return;
            }

            if (_historyIndex >= _history.Count)
            {
                _historyDraft = CommandText;
                _historyIndex = _history.Count;
            }

            if (_historyIndex > 0)
            {
                _historyIndex--;
                CommandText = _history[_historyIndex];
            }
        }

        /// <summary>↓ 回到较新的历史；越过最新一条时恢复输入到一半的草稿。</summary>
        public void NextCommand()
        {
            if (_history.Count == 0 || _historyIndex >= _history.Count)
            {
                return;
            }

            _historyIndex++;
            CommandText = _historyIndex >= _history.Count
                ? _historyDraft
                : _history[_historyIndex];
        }

        /// <summary>页签重新选中时刷新提示符里的工作区路径。</summary>
        public override void OnActivated()
        {
            ResetHeader();
        }

        private bool CanRun()
        {
            return !_isRunning
                && _services != null
                && CurrentWorkspace() != null
                && !string.IsNullOrWhiteSpace(CommandText);
        }

        private void RunFromInput()
        {
            if (!CanRun())
            {
                return;
            }

            string command = CommandText.Trim();
            Remember(command);
            CommandText = string.Empty;
            _ = RunAsync(command);
        }

        private void Remember(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                return;
            }

            if (_history.Count == 0
                || !string.Equals(_history[_history.Count - 1], command, StringComparison.Ordinal))
            {
                _history.Add(command);
                if (_history.Count > 50)
                {
                    _history.RemoveAt(0);
                }
            }

            _historyIndex = _history.Count;
            _historyDraft = string.Empty;
        }

        private async Task RunAsync(string command)
        {
            Workspace workspace = CurrentWorkspace();
            if (workspace == null)
            {
                Append(Strings.TerminalNoWorkspace, TerminalLineKind.Meta);
                return;
            }

            Append(PromptText + " " + command, TerminalLineKind.Command);
            IsRunning = true;
            _runCancellation = new CancellationTokenSource();

            try
            {
                string sessionId = _sessionIdProvider == null ? null : _sessionIdProvider();
                if (string.IsNullOrWhiteSpace(sessionId))
                {
                    // 没有活动会话时也给审批一个稳定 id；审批卡只按 requestId 结算。
                    sessionId = _fallbackSessionId;
                }

                PermissionMode mode = _permissionProvider == null
                    ? PermissionMode.WorkspaceWrite
                    : PermissionPolicy.Normalize(_permissionProvider());

                var call = new ToolCall
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = "pwsh",
                    ArgumentsJson = BuildArguments(command)
                };

                var context = new ToolContext
                {
                    SessionId = sessionId,
                    WorkspaceId = workspace.Id,
                    WorkspaceRoot = workspace.Path,
                    Sandbox = new WorkspacePathSandbox(workspace.Path, new FileSystemPathProbe()),
                    ApprovalPolicy = _services.Settings.Agent.ApprovalPolicy,
                    PermissionMode = mode,
                    PermissionModeProvider = _permissionProvider,
                    CommandSandbox = CommandSandboxFactory.ForWorkspace(workspace.Path),
                    Now = DateTimeOffset.Now
                };

                ToolExecution execution = await _services.Dispatcher.ExecuteAsync(
                    call,
                    context,
                    _runCancellation.Token);

                OnUi(() => AppendResult(execution));
            }
            catch (OperationCanceledException)
            {
                OnUi(() =>
                {
                    Append(Strings.TerminalStop, TerminalLineKind.Meta);
                    _statusText = Strings.TerminalStop;
                    OnPropertyChanged(nameof(StatusText));
                });
            }
            catch (Exception exception)
            {
                OnUi(() =>
                {
                    Append("终端错误：" + exception.Message, TerminalLineKind.Error);
                    _statusText = "失败";
                    OnPropertyChanged(nameof(StatusText));
                });
            }
            finally
            {
                OnUi(() =>
                {
                    if (_runCancellation != null)
                    {
                        _runCancellation.Dispose();
                        _runCancellation = null;
                    }

                    IsRunning = false;
                    CommandManager.InvalidateRequerySuggested();
                });
            }
        }

        /// <summary>调度器的 await 可能在线程池上完成；集合与命令状态一律回到 UI 线程再改。</summary>
        private void OnUi(Action action)
        {
            if (action == null)
            {
                return;
            }

            if (_dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                _dispatcher.Invoke(action);
            }
        }

        private void AppendResult(ToolExecution execution)
        {
            ToolResult result = execution == null ? null : execution.Result;
            if (result == null)
            {
                Append("命令没有返回结果。", TerminalLineKind.Error);
                _statusText = "失败";
                OnPropertyChanged(nameof(StatusText));
                return;
            }

            int before = Lines.Count;
            AppendToolContent(result.Content, !result.IsSuccess);
            if (Lines.Count == before)
            {
                Append(result.IsSuccess ? "(无输出)" : "命令执行失败。", result.IsSuccess
                    ? TerminalLineKind.Meta
                    : TerminalLineKind.Error);
            }

            if (!result.IsSuccess && !string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                Append(result.ErrorMessage, TerminalLineKind.Error);
            }

            _statusText = result.IsSuccess ? Strings.TerminalReady : "失败";
            OnPropertyChanged(nameof(StatusText));
        }

        /// <summary>
        /// 工具的正文是给模型看的：前两行是命令与执行环境，stdout / stderr 还带分节标记。
        /// 终端里命令已经回显过，这里只保留输出，并把执行环境降成一行 meta。
        /// </summary>
        private void AppendToolContent(string content, bool failed)
        {
            string normalized = (content ?? string.Empty)
                .Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .TrimEnd('\n');
            if (normalized.Length == 0)
            {
                return;
            }

            TerminalLineKind kind = failed ? TerminalLineKind.Error : TerminalLineKind.Output;
            string[] lines = normalized.Split('\n');
            foreach (string raw in lines)
            {
                string line = raw.TrimEnd('\r');
                if (line.StartsWith("命令：", StringComparison.Ordinal))
                {
                    continue;
                }

                if (line.StartsWith("PowerShell · ", StringComparison.Ordinal))
                {
                    // 调度器的执行环境摘要只给工具卡用；终端里保持命令 / 输出 / 提示符三段。
                    continue;
                }

                if (string.Equals(line, "[stdout]", StringComparison.Ordinal))
                {
                    kind = TerminalLineKind.Output;
                    continue;
                }

                if (string.Equals(line, "[stderr]", StringComparison.Ordinal))
                {
                    kind = TerminalLineKind.Error;
                    continue;
                }

                Append(line, kind);
            }
        }

        private void Stop()
        {
            if (_runCancellation != null)
            {
                try
                {
                    _runCancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // 命令刚好结束，忽略。
                }
            }
        }

        private void Clear()
        {
            Lines.Clear();
            _statusText = Strings.TerminalReady;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(HasOutput));
        }

        private void ResetHeader()
        {
            Workspace workspace = CurrentWorkspace();
            if (workspace == null || string.IsNullOrWhiteSpace(workspace.Path))
            {
                PromptText = "PS>";
                PromptToolTip = "PS>";
                return;
            }

            PromptText = "PS " + CompactPath(workspace.Path) + ">";
            PromptToolTip = "PS " + workspace.Path + ">";
        }

        /// <summary>提示符里只保留盘符与最后一级目录，避免长工作区路径把命令行挤出屏幕。</summary>
        private static string CompactPath(string path)
        {
            string trimmed = (path ?? string.Empty).TrimEnd('\\', '/');
            if (trimmed.Length <= 36)
            {
                return trimmed;
            }

            string root = Path.GetPathRoot(trimmed) ?? string.Empty;
            string leaf = Path.GetFileName(trimmed);
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(leaf))
            {
                return trimmed.Length <= 48 ? trimmed : trimmed.Substring(0, 47) + "…";
            }

            string compact = root + "…\\" + leaf;
            return compact.Length <= 48 ? compact : trimmed.Substring(0, 47) + "…";
        }

        private Workspace CurrentWorkspace()
        {
            return _workspaceProvider == null ? null : _workspaceProvider();
        }

        private void Append(string text, TerminalLineKind kind)
        {
            Lines.Add(new TerminalLineViewModel(text ?? string.Empty, kind));
            while (Lines.Count > MaxLines)
            {
                Lines.RemoveAt(0);
            }

            OnPropertyChanged(nameof(HasOutput));
        }

        private static string BuildArguments(string command)
        {
            JsonValue root = JsonValue.NewObject();
            root["command"] = JsonValue.From(command);

            // 终端面板是用户手输命令，没有模型生成的一句话描述：不写 description，
            // 审批标题与工具行会退回「执行命令」/命令原文，避免显示成泛泛的“终端命令”。
            return JsonWriter.Write(root);
        }
    }

    public enum TerminalLineKind
    {
        Command,
        Output,
        Error,
        Meta
    }

    /// <summary>终端输出的一行；视图按 <see cref="Kind"/> 换色，等宽字体由视图统一。</summary>
    public sealed class TerminalLineViewModel
    {
        public TerminalLineViewModel(string text, TerminalLineKind kind)
        {
            Text = text ?? string.Empty;
            Kind = kind;
        }

        public string Text { get; }

        public TerminalLineKind Kind { get; }

        public bool IsCommand
        {
            get { return Kind == TerminalLineKind.Command; }
        }

        public bool IsError
        {
            get { return Kind == TerminalLineKind.Error; }
        }

        public bool IsMeta
        {
            get { return Kind == TerminalLineKind.Meta; }
        }
    }
}
