using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using MiaoWu.Core.Agents.Tools;

namespace MiaoWu.Core.Context
{
    /// <summary>
    /// 运行时上下文的一段具名贡献。与系统提示分节不同，它不参与“稳定前缀”，
    /// 而是每次变化时作为一条 <c>&lt;system-reminder&gt;</c> 用户消息追加到历史，
    /// 因此切换模式 / 权限 / 模型不会改写系统提示、不会打掉上游前缀缓存。
    /// </summary>
    public sealed class RuntimeContextSection
    {
        /// <summary>稳定名字，用于比较“这次快照和上次是否一样”。</summary>
        public string Name { get; set; }

        /// <summary>输出顺序；小的在前，相同顺序按名字的序数比较。</summary>
        public int Order { get; set; }

        /// <summary>模型可见正文；空文本的段会被丢弃。</summary>
        public string Text { get; set; }

        public RuntimeContextSection Clone()
        {
            return new RuntimeContextSection
            {
                Name = Name,
                Order = Order,
                Text = Text
            };
        }
    }

    /// <summary>
    /// 一次快照装配可用的运行时事实。来源只能读它，不得在内部修改会话。
    /// </summary>
    public sealed class RuntimeContextRequest
    {
        public string SessionId { get; set; }

        public string WorkspaceRoot { get; set; }

        /// <summary>
        /// 会话工作目录（<c>working_directory</c> 工具可以切换）；为空表示还没切换过，
        /// 按工作区根处理。文件类工具的相对路径仍相对工作区根解析。
        /// </summary>
        public string SessionWorkingDirectory { get; set; }

        /// <summary>本次请求实际使用的路由（可能与会话默认值不同）。</summary>
        public string ProviderId { get; set; }

        public string ModelId { get; set; }

        /// <summary>装配这次请求的时刻（来自会话时钟）。</summary>
        public DateTimeOffset Now { get; set; }

        public bool PlanMode { get; set; }

        public PermissionMode PermissionMode { get; set; }

        /// <summary>本会话的审批策略；完全权限档下不再询问用户。</summary>
        public ToolApprovalPolicy ApprovalPolicy { get; set; }

        /// <summary>
        /// 本步实际交给模型的工具数量；计划模式下是被裁剪后的数量。
        /// 内置来源不再渲染它（工具清单本身就是请求里的声明），保留给宿主自定义来源。
        /// </summary>
        public int ToolCount { get; set; }

        /// <summary>模型窗口；未知为 0。</summary>
        public int ContextWindow { get; set; }

        /// <summary>本步请求的输出上限；未知为 0。</summary>
        public int MaxOutputTokens { get; set; }

        /// <summary>
        /// 模型是否支持思考通道。思考由请求参数 <c>reasoning_effort</c> 控制，
        /// 内置来源不再渲染它，保留给宿主自定义来源。
        /// </summary>
        public bool SupportsReasoning { get; set; }

        /// <summary>当前轮次里已经开始的步骤序号（从 1 开始）。</summary>
        public int StepIndex { get; set; }

        /// <summary>当前压缩 Epoch（两次压缩之间为一个 Epoch，从 1 开始）。</summary>
        public int Epoch { get; set; }

        /// <summary>
        /// 本会话在协作树里的身份；为空表示这个会话不参与子智能体协作
        /// （例如设置里关掉了子智能体），身份段与深度段都不渲染。
        /// </summary>
        public MiaoWu.Core.Agents.Subagents.SubagentIdentity Self { get; set; }

        /// <summary>本会话是否是委派子级：为 true 时审批从不询问、需要审批即拒绝。</summary>
        public bool IsDelegatedChild { get; set; }

        /// <summary>解析后的委派深度上限（0 表示禁止委派）。</summary>
        public int MaxDepth { get; set; }
    }

    /// <summary>
    /// 运行时上下文来源：把一组当前事实渲染成一段文本。实现必须无副作用；
    /// 抛异常只跳过该段，不影响这一轮请求。
    /// </summary>
    public interface IRuntimeContextSource
    {
        /// <summary>稳定名字，也是快照里这一段的名字。</summary>
        string Name { get; }

        /// <summary>输出顺序。</summary>
        int Order { get; }

        /// <summary>渲染本段；返回空表示这次没有可说的。</summary>
        string Build(RuntimeContextRequest request);
    }

    /// <summary>
    /// 来源注册表：按顺序求值、按名字去重（后注册的覆盖先注册的）、
    /// 单个来源失败只跳过它。宿主可以追加自己的来源，替换默认来源。
    /// </summary>
    public sealed class RuntimeContextRegistry
    {
        private readonly IReadOnlyList<IRuntimeContextSource> _sources;

        public RuntimeContextRegistry(IEnumerable<IRuntimeContextSource> sources)
        {
            var list = new List<IRuntimeContextSource>();
            if (sources != null)
            {
                foreach (IRuntimeContextSource source in sources)
                {
                    if (source != null && !string.IsNullOrEmpty(source.Name))
                    {
                        list.Add(source);
                    }
                }
            }

            _sources = list;
        }

        /// <summary>
        /// 生产默认来源，顺序与 DSH 的 <c>CONTEXT_ORDERS</c> 对齐：
        /// 执行目录 → 文件策略 → 审批策略 → 子智能体身份 → 子智能体深度 → 计划模式 → 模型路由。
        /// </summary>
        public static RuntimeContextRegistry CreateDefault()
        {
            return new RuntimeContextRegistry(new IRuntimeContextSource[]
            {
                new WorkingDirectoryRuntimeContextSource(),
                new SandboxPolicyRuntimeContextSource(),
                new ApprovalPolicyRuntimeContextSource(),
                new MiaoWu.Core.Agents.Subagents.SubagentIdentityRuntimeContextSource(),
                new MiaoWu.Core.Agents.Subagents.SubagentDepthRuntimeContextSource(),
                new PlanModeRuntimeContextSource(),
                new ModelRouteRuntimeContextSource()
            });
        }

        /// <summary>
        /// 求值全部来源，返回按 order、name 排好序的非空段。
        /// 同名时后注册的覆盖先注册的（与设置 / 预设的覆盖顺序一致）。
        /// </summary>
        public IReadOnlyList<RuntimeContextSection> Collect(RuntimeContextRequest request)
        {
            var byName = new Dictionary<string, RuntimeContextSection>(StringComparer.Ordinal);
            if (request == null)
            {
                return new List<RuntimeContextSection>();
            }

            foreach (IRuntimeContextSource source in _sources)
            {
                try
                {
                    string text = source.Build(request);
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        continue;
                    }

                    byName[source.Name] = new RuntimeContextSection
                    {
                        Name = source.Name,
                        Order = source.Order,
                        Text = text.Trim()
                    };
                }
                catch (Exception)
                {
                    // 运行时上下文是增强信息：单个来源坏掉时退回少一段，而不是让整轮失败。
                }
            }

            var sections = new List<RuntimeContextSection>(byName.Values);
            sections.Sort(CompareSections);
            return sections;
        }

        private static int CompareSections(RuntimeContextSection left, RuntimeContextSection right)
        {
            if (left == null)
            {
                return right == null ? 0 : 1;
            }

            if (right == null)
            {
                return -1;
            }

            int byOrder = left.Order.CompareTo(right.Order);
            if (byOrder != 0)
            {
                return byOrder;
            }

            return string.CompareOrdinal(left.Name, right.Name);
        }
    }

    /// <summary>
    /// 一组已经落定的运行时上下文快照。它同时是持久化单位：JSONL 里一条
    /// <c>context.snapshot</c> 事件、模型历史里插在 <see cref="AnchorMessageId"/>
    /// 那条消息之后的一条用户消息。
    /// </summary>
    public sealed class RuntimeContextSnapshot
    {
        public string Id { get; set; }

        /// <summary>注入位置前一条消息的 id；请求装配时按它把快照插回原处。</summary>
        public string AnchorMessageId { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        /// <summary>是否是这个会话的第一份快照（首份不宣称取代旧内容）。</summary>
        public bool First { get; set; }

        /// <summary>模型可见正文（含 <c>&lt;system-reminder&gt;</c> 包装）。</summary>
        public string Text { get; set; }

        public List<RuntimeContextSection> Sections { get; set; }

        public RuntimeContextSnapshot Clone()
        {
            var copy = new RuntimeContextSnapshot
            {
                Id = Id,
                AnchorMessageId = AnchorMessageId,
                CreatedAt = CreatedAt,
                First = First,
                Text = Text,
                Sections = new List<RuntimeContextSection>()
            };

            if (Sections != null)
            {
                foreach (RuntimeContextSection section in Sections)
                {
                    if (section != null)
                    {
                        copy.Sections.Add(section.Clone());
                    }
                }
            }

            return copy;
        }
    }

    /// <summary>一次投影的结论：是否要注入、正文是什么、记录哪些段。</summary>
    public sealed class RuntimeContextDecision
    {
        public bool ShouldInject { get; set; }

        public bool FirstSnapshot { get; set; }

        public string Text { get; set; }

        public IReadOnlyList<RuntimeContextSection> Sections { get; set; }
    }

    /// <summary>
    /// 快照去重与“取代”语义：只比较有序的 name + text，不比较包装文案；
    /// 未提交的候选不推进状态，因此失败 / 取消的那一步不会污染比对基线。
    /// </summary>
    public sealed class RuntimeContextProjection
    {
        private IReadOnlyList<RuntimeContextSection> _retained;

        /// <summary>是否已经有过快照（包括在压缩里被移除的那一份）。</summary>
        public bool HasSnapshot { get; private set; }

        /// <summary>当前仍保留的段；<c>null</c> 表示曾经有、现在没了。</summary>
        public IReadOnlyList<RuntimeContextSection> Retained
        {
            get { return _retained; }
        }

        /// <summary>被保留快照的锚点消息 id；恢复后用于判断它是否已被压缩覆盖。</summary>
        public string AnchorMessageId { get; private set; }

        /// <summary>从会话记录恢复：仍然存活的那一份快照。</summary>
        public void Restore(RuntimeContextSnapshot snapshot)
        {
            HasSnapshot = true;
            AnchorMessageId = snapshot == null ? null : snapshot.AnchorMessageId;
            _retained = snapshot == null ? null : snapshot.Sections;
        }

        /// <summary>快照被压缩覆盖 / 锚点消息消失：下一份快照要用“取代”文案重新注入。</summary>
        public void Forget()
        {
            HasSnapshot = true;
            AnchorMessageId = null;
            _retained = null;
        }

        /// <summary>
        /// 内容有变化才产出候选；没有任何段且从未注入过时什么都不发。
        /// </summary>
        public RuntimeContextDecision Project(IReadOnlyList<RuntimeContextSection> sections)
        {
            IReadOnlyList<RuntimeContextSection> current = sections ?? new List<RuntimeContextSection>();
            bool first = !HasSnapshot;
            if (!HasSnapshot && current.Count == 0)
            {
                return new RuntimeContextDecision { ShouldInject = false };
            }

            if (_retained != null && SectionsEqual(_retained, current))
            {
                return new RuntimeContextDecision { ShouldInject = false };
            }

            return new RuntimeContextDecision
            {
                ShouldInject = true,
                FirstSnapshot = first,
                Text = RuntimeContextText.Render(current, first),
                Sections = current
            };
        }

        /// <summary>候选真正落盘后推进基线；锚点用于下次判断是否被压缩覆盖。</summary>
        public void Commit(RuntimeContextDecision decision, string anchorMessageId)
        {
            if (decision == null || !decision.ShouldInject)
            {
                return;
            }

            HasSnapshot = true;
            _retained = decision.Sections;
            AnchorMessageId = anchorMessageId;
        }

        /// <summary>段列表的有序比较：名字与正文都相同才算“没有变化”。</summary>
        public static bool SectionsEqual(
            IReadOnlyList<RuntimeContextSection> left,
            IReadOnlyList<RuntimeContextSection> right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left == null || right == null)
            {
                return false;
            }

            if (left.Count != right.Count)
            {
                return false;
            }

            for (int i = 0; i < left.Count; i++)
            {
                RuntimeContextSection a = left[i];
                RuntimeContextSection b = right[i];
                if (a == null || b == null)
                {
                    if (a != b)
                    {
                        return false;
                    }

                    continue;
                }

                if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal)
                    || !string.Equals(a.Text, b.Text, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>快照的模型可见包装：<c>&lt;system-reminder&gt;</c> + 首份 / 取代说明。</summary>
    public static class RuntimeContextText
    {
        public const string Cleared =
            "<system-reminder>\n当前运行时上下文：无。此前的运行时上下文快照不再生效。\n</system-reminder>";

        /// <summary>
        /// 渲染一份快照。首份说明“当前会话的环境”，之后明确取代此前版本
        /// （包括压缩摘要里保留的版本），与 DSH 的 runtime-context 语义一致。
        /// </summary>
        public static string Render(IReadOnlyList<RuntimeContextSection> sections, bool first)
        {
            if (sections == null || sections.Count == 0)
            {
                return Cleared;
            }

            var body = new StringBuilder();
            foreach (RuntimeContextSection section in sections)
            {
                if (section == null || string.IsNullOrWhiteSpace(section.Text))
                {
                    continue;
                }

                if (body.Length > 0)
                {
                    body.AppendLine();
                    body.AppendLine();
                }

                body.Append(Escape(section.Text.Trim()));
            }

            // 起点说明只有一句，取代说明再加“取代先前的快照”：与 DSH 的 runtime-context
            // 说明一致（<system-reminder> 本身已经把这批文字框成“不是用户消息”）。
            string intro = first
                ? "以下信息描述你当前所处的会话。"
                : "以下信息描述你当前所处的会话，取代先前的快照（包括保留在对话摘要中的版本）。";

            return "<system-reminder>\n"
                + intro
                + "\n\n"
                + body
                + "\n</system-reminder>";
        }

        /// <summary>正文里字面的结束标签会被转义，避免它提前关掉插件自己的包装。</summary>
        private static string Escape(string text)
        {
            return text.Replace("</system-reminder", "<\\/system-reminder");
        }
    }

    /// <summary>
    /// 会话工作目录：<c>working_directory</c> 工具可以切换，切换后由下一份快照取代旧值。
    /// 系统提示里的 <c>&lt;cwd&gt;</c> 是工作区根（相对路径基准与沙箱边界），两者不是一回事。
    /// </summary>
    public sealed class WorkingDirectoryRuntimeContextSource : IRuntimeContextSource
    {
        public string Name
        {
            get { return "working-directory:current"; }
        }

        public int Order
        {
            get { return 100; }
        }

        public string Build(RuntimeContextRequest request)
        {
            if (request == null)
            {
                return null;
            }

            string root = PathText.Trim(request.WorkspaceRoot);
            string current = PathText.Trim(request.SessionWorkingDirectory);
            if (current.Length == 0)
            {
                current = root;
            }

            if (current.Length == 0)
            {
                return null;
            }

            var builder = new StringBuilder();
            builder.Append("当前工作目录：\"").Append(current).Append("\"。");
            if (root.Length == 0 || PathText.Same(current, root))
            {
                builder.Append("文件类工具与 pwsh 都以它为基准。");
            }
            else
            {
                builder.Append("文件类工具的相对路径仍相对工作区根 \"").Append(root)
                    .Append("\" 解析，pwsh 默认在工作目录下执行。");
            }

            return builder.ToString();
        }
    }

    /// <summary>
    /// 文件策略：默认权限档把写文件与命令限制在工作区内（命令走工作区沙箱），
    /// 完全权限档不再限制范围。与 DSH 的 <c>sandbox:policy</c> 一样，这段只描述策略本身，
    /// 并明确“不要仅凭这条策略就拒绝必要的修改”。
    /// </summary>
    public sealed class SandboxPolicyRuntimeContextSource : IRuntimeContextSource
    {
        public string Name
        {
            get { return "sandbox:policy"; }
        }

        public int Order
        {
            get { return 110; }
        }

        public string Build(RuntimeContextRequest request)
        {
            if (request == null)
            {
                return null;
            }

            if (PermissionPolicy.Normalize(request.PermissionMode) == PermissionMode.FullAccess)
            {
                return "文件策略：danger-full-access。文件沙箱不限制修改范围，工作区外的写入也可能成功；"
                    + "危险命令黑名单仍然会拦截。只改用户这次请求涉及的部分。";
            }

            string root = PathText.Trim(request.WorkspaceRoot);
            var builder = new StringBuilder();
            builder.Append("文件策略：workspace-write。写文件与命令被限制在工作区");
            if (root.Length > 0)
            {
                builder.Append(" \"").Append(root).Append("\" ");
            }

            builder.Append("内（命令在工作区沙箱里执行；沙箱不可用时退回逐次审批）。工作区内写文件不再逐次询问，越界写入由路径沙箱直接拒绝。");
            builder.Append("不要仅凭这条策略就拒绝必要的修改：先正常调用工具，再按返回的拒绝与升级指引处理。");
            return builder.ToString();
        }
    }

    /// <summary>
    /// 审批策略：模型需要知道这次会不会停下来等人。完全权限档不再询问；默认权限档
    /// 按 <see cref="ToolApprovalPolicy"/> 区分“先问人”与“直接执行”。注意 MiaoWu 的
    /// <see cref="ToolApprovalPolicy.Never"/> 是不询问、直接执行（fail-open），与 DSH 的
    /// fail-closed 不同，文案不能照抄。
    /// </summary>
    public sealed class ApprovalPolicyRuntimeContextSource : IRuntimeContextSource
    {
        public string Name
        {
            get { return "approval:policy"; }
        }

        public int Order
        {
            get { return 115; }
        }

        public string Build(RuntimeContextRequest request)
        {
            if (request == null)
            {
                return null;
            }

            if (PermissionPolicy.Normalize(request.PermissionMode) == PermissionMode.FullAccess)
            {
                return "审批策略：本会话不询问用户，需要审批的操作直接执行。";
            }

            return request.ApprovalPolicy == ToolApprovalPolicy.Never
                ? "审批策略：不询问用户，需要审批的操作直接执行；不要因为没弹审批就扩大改动面。"
                : "审批策略：需要审批的操作会先询问用户，等待期间不要重复调用同一个工具。";
        }
    }

    /// <summary>
    /// 计划模式规则：工具清单被裁成只读，模型必须知道这是模式限制而不是工具缺失。
    /// DSH 把同样的规则放在系统提示分节（<c>PLAN_POLICY</c>），MiaoWu 只有一条系统消息，
    /// 写进提示会改写稳定前缀，因此放进快照、由“取代”承担模式切换。
    /// </summary>
    public sealed class PlanModeRuntimeContextSource : IRuntimeContextSource
    {
        public string Name
        {
            get { return "plan:policy"; }
        }

        public int Order
        {
            get { return 120; }
        }

        public string Build(RuntimeContextRequest request)
        {
            if (request == null || !request.PlanMode)
            {
                return null;
            }

            return "计划模式：这一轮只做调研与方案设计，不要编辑或修改任何内容——不写文件、不改文件、不执行会改状态的命令。"
                + "工具清单里没有 write / edit / pwsh / 定时任务 / 目标类工具，"
                + "这是计划模式的限制，不是工具缺失；不要尝试调用它们，也不要假装调用。"
                + "不要声称已经写入文件、执行命令或改变了任何状态，也不要在回答里贴出要落盘的完整补丁内容。"
                + "请只读地读代码、搜代码、查资料，然后给出可执行的计划方案：目标与范围、按顺序的步骤、涉及的文件、风险与验证方式。"
                + (request.Self == null
                    ? string.Empty
                    : "子智能体工具在计划模式下也不可用（委派会让被委派者绕过只读限制），同样不要尝试调用。")
                + "你没有退出计划模式的工具，也没有审批通道：把方案直接写在回答里即可，"
                + "由用户在权限菜单里换成「默认权限 / 完全权限」后再开始动手。";
        }
    }

    /// <summary>路径文本的显示与比较辅助：只用于快照里的展示与“是否同一个目录”的判断。</summary>
    internal static class PathText
    {
        /// <summary>去掉首尾空白与末尾分隔符；盘符根与 UNC 根保持原样。</summary>
        public static string Trim(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            string value = path.Trim();
            string trimmed = value.TrimEnd('\\', '/');
            return trimmed.Length == 0 || trimmed.EndsWith(":", StringComparison.Ordinal)
                ? value
                : trimmed;
        }

        /// <summary>按 Windows 习惯比较两个目录（忽略大小写与末尾分隔符）。</summary>
        public static bool Same(string left, string right)
        {
            return string.Equals(Trim(left), Trim(right), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 本次请求实际使用的模型路由与预算。换模型是运行时事实，写进快照后
    /// 系统提示无需改动，下一轮请求里模型就知道自己现在用的是哪条路由。
    /// </summary>
    public sealed class ModelRouteRuntimeContextSource : IRuntimeContextSource
    {
        public string Name
        {
            get { return "model:route"; }
        }

        public int Order
        {
            get { return 210; }
        }

        public string Build(RuntimeContextRequest request)
        {
            if (request == null
                || (string.IsNullOrWhiteSpace(request.ProviderId) && string.IsNullOrWhiteSpace(request.ModelId)))
            {
                return null;
            }

            var builder = new StringBuilder();
            builder.Append("当前模型：")
                .Append(string.IsNullOrWhiteSpace(request.ProviderId) ? "-" : request.ProviderId.Trim())
                .Append('/')
                .Append(string.IsNullOrWhiteSpace(request.ModelId) ? "-" : request.ModelId.Trim());

            var limits = new List<string>();
            if (request.ContextWindow > 0)
            {
                limits.Add("上下文窗口 " + request.ContextWindow.ToString(CultureInfo.InvariantCulture) + " tokens");
            }

            if (request.MaxOutputTokens > 0)
            {
                limits.Add("单次输出上限 " + request.MaxOutputTokens.ToString(CultureInfo.InvariantCulture) + " tokens");
            }

            if (limits.Count > 0)
            {
                builder.Append("（").Append(string.Join("，", limits)).Append("）");
            }

            builder.Append("。");
            return builder.ToString();
        }
    }
}
