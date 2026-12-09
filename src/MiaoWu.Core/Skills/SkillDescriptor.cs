using System;
using System.Collections.Generic;

namespace MiaoWu.Core.Skills
{
    /// <summary>技能来源。工作区技能优先于用户级技能，同名时后者被覆盖。</summary>
    public enum SkillSource
    {
        /// <summary>当前工作区 <c>.miaowu\skills</c>。</summary>
        Workspace = 0,

        /// <summary>用户级技能目录（对全部工作区可见）。</summary>
        User = 1,

        /// <summary>技能池（<c>用户目录\.miaowu\skill-pool</c>），能力市场只展示这一层。</summary>
        Pool = 2
    }

    /// <summary>诊断级别：错误会阻止加载，警告只提示。</summary>
    public enum SkillDiagnosticLevel
    {
        Warning = 0,
        Error = 1
    }

    /// <summary>技能目录里的一项诊断；路径是可选的绝对路径。</summary>
    public sealed class SkillDiagnostic
    {
        public SkillDiagnostic(SkillDiagnosticLevel level, string code, string message, string path = null)
        {
            Level = level;
            Code = code ?? string.Empty;
            Message = message ?? string.Empty;
            Path = path;
        }

        public SkillDiagnosticLevel Level { get; }

        public string Code { get; }

        public string Message { get; }

        public string Path { get; }
    }

    /// <summary>技能目录内的一个附加文件（相对路径 + 大小）。</summary>
    public sealed class SkillFileEntry
    {
        public SkillFileEntry(string relativePath, string fullPath, long sizeBytes)
        {
            RelativePath = relativePath ?? string.Empty;
            FullPath = fullPath ?? string.Empty;
            SizeBytes = sizeBytes;
        }

        public string RelativePath { get; }

        public string FullPath { get; }

        public long SizeBytes { get; }
    }

    /// <summary>
    /// 一条技能目录项。正文不常驻内存，只在打开「正文」页或工具加载时读取。
    /// </summary>
    public sealed class SkillDescriptor
    {
        /// <summary>
        /// 程序预设技能的标记文件：出现在技能文件夹里表示这份内容由应用释放并随应用更新，
        /// 能力市场把它标成「预设」，并在技能详情里说明停用即可、不必删除。
        /// </summary>
        public const string PresetMarkerFileName = "preset.json";

        public string Name { get; set; }

        public string Description { get; set; }

        /// <summary><c>SKILL.md</c> 或旧式根层 <c>.md</c> 的绝对路径。</summary>
        public string BodyPath { get; set; }

        /// <summary>技能目录；旧式根层 <c>.md</c> 时为 <c>null</c>。</summary>
        public string DirectoryPath { get; set; }

        public SkillSource Source { get; set; }

        /// <summary>是否为旧式 <c>.miaowu\skills\name.md</c>，而不是文件夹 + SKILL.md。</summary>
        public bool IsLegacy { get; set; }

        /// <summary>
        /// 是否为程序预设技能（文件夹里有 <see cref="PresetMarkerFileName"/>）。
        /// 预设技能的来源仍是用户级目录，只是内容由应用释放、会随应用更新覆盖。
        /// </summary>
        public bool IsPreset { get; set; }

        /// <summary>名称 / 描述齐全且正文是可读 UTF-8 时为 true。</summary>
        public bool IsValid { get; set; }

        /// <summary>无法加载时的一行原因，例如「缺少 description」。</summary>
        public string InvalidReason { get; set; }

        /// <summary>当前工作区是否启用；由 catalog 服务结合 skills.json 填写。</summary>
        public bool IsEnabled { get; set; }

        /// <summary>技能池条目是否已在用户级技能目录里激活（有一份同名副本）。</summary>
        public bool IsUserActivated { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        public long SizeBytes { get; set; }

        public int LineCount { get; set; }

        public IReadOnlyList<SkillFileEntry> Files { get; set; }

        public IReadOnlyList<SkillDiagnostic> Diagnostics { get; set; }

        /// <summary>跨工作区稳定的行标识：来源 + 名称。</summary>
        public string Key
        {
            get
            {
                string prefix;
                switch (Source)
                {
                    case SkillSource.Workspace:
                        prefix = "w:";
                        break;
                    case SkillSource.Pool:
                        prefix = "p:";
                        break;
                    default:
                        prefix = "u:";
                        break;
                }

                return prefix + (Name ?? string.Empty).ToLowerInvariant();
            }
        }
    }

    /// <summary>一次技能扫描的完整结果。</summary>
    public sealed class SkillCatalog
    {
        public SkillCatalog(string workspaceRoot)
        {
            WorkspaceRoot = workspaceRoot;
            Skills = new List<SkillDescriptor>();
            Diagnostics = new List<SkillDiagnostic>();
            Disabled = new List<string>();
            ScannedAt = DateTimeOffset.Now;
        }

        public string WorkspaceRoot { get; }

        public IReadOnlyList<SkillDescriptor> Skills { get; set; }

        public IReadOnlyList<SkillDiagnostic> Diagnostics { get; set; }

        /// <summary><c>skills.json</c> 里的停用名单（小写名称）。</summary>
        public IReadOnlyList<string> Disabled { get; set; }

        public DateTimeOffset ScannedAt { get; set; }
    }

    /// <summary>导入技能文件夹的结果。</summary>
    public enum SkillImportStatus
    {
        Imported = 0,
        NoWorkspace = 1,
        InvalidSource = 2,
        Conflict = 3,
        Failed = 4
    }

    public sealed class SkillImportResult
    {
        public SkillImportStatus Status { get; set; }

        public string Name { get; set; }

        public string Message { get; set; }

        public SkillDescriptor Skill { get; set; }
    }

    /// <summary>删除技能池技能的结果。</summary>
    public enum SkillDeleteStatus
    {
        Deleted = 0,
        PresetSkill = 1,
        InvalidSource = 2,
        Failed = 3
    }

    public sealed class SkillDeleteResult
    {
        public SkillDeleteStatus Status { get; set; }

        public string Name { get; set; }

        public string Message { get; set; }

        /// <summary>连同母本一起删掉的已激活副本数量（用户级 / 各工作区）。</summary>
        public int RemovedCopies { get; set; }
    }

    /// <summary>激活 / 取消激活的结果。</summary>
    public enum SkillActivationStatus
    {
        /// <summary>已复制到目标技能目录。</summary>
        Activated = 0,

        /// <summary>已从目标技能目录删除副本。</summary>
        Deactivated = 1,

        /// <summary>目标技能目录里已经有同名副本，没有写盘。</summary>
        AlreadyActive = 2,

        /// <summary>目标技能目录里没有同名副本，无需删除。</summary>
        NotActive = 3,

        Failed = 4
    }

    public sealed class SkillActivationResult
    {
        public SkillActivationStatus Status { get; set; }

        public string Name { get; set; }

        public string Message { get; set; }

        /// <summary>为保持用户级 / 工作区级互斥而删掉的其它目录副本数量。</summary>
        public int ExclusiveCopiesRemoved { get; set; }

        /// <summary>互斥清理时删除失败的目录数量；失败时副本会留在原处。</summary>
        public int ExclusiveRemovalFailures { get; set; }
    }

    /// <summary>工作区级激活的目标：工作区标识、显示名与根目录。</summary>
    public sealed class SkillWorkspaceTarget
    {
        public SkillWorkspaceTarget(string id, string name, string rootPath)
        {
            Id = id ?? string.Empty;
            Name = name ?? string.Empty;
            RootPath = rootPath ?? string.Empty;
        }

        public string Id { get; }

        public string Name { get; }

        public string RootPath { get; }
    }

    /// <summary>
    /// 技能目录服务：扫描工作区 / 用户级技能与技能池，读写工作区级启用状态，
    /// 在技能池与用户级 / 工作区级目录之间激活技能，导入技能文件夹。
    /// 页面与 <c>skill</c> 工具共用同一份扫描与过滤规则，避免界面看到的和模型可用的不一致。
    /// </summary>
    public interface ISkillCatalogService
    {
        /// <summary>用户级技能目录；没有配置时为空串。</summary>
        string UserSkillsDirectory { get; }

        /// <summary>技能池目录（所有技能的母本）；没有配置时为空串。</summary>
        string SkillPoolDirectory { get; }

        /// <summary>扫描一次。工作区为空时只返回用户级技能；异常写进 catalog 诊断，不抛出。</summary>
        SkillCatalog Load(string workspaceRoot);

        /// <summary>扫描技能池；池内技能不参与工作区启用名单，只标注用户级激活状态。</summary>
        SkillCatalog LoadPool();

        /// <summary>写入 / 移除工作区 <c>.miaowu\skills.json</c> 里的停用名单。</summary>
        bool SetEnabled(string workspaceRoot, string name, bool enabled);

        /// <summary>把一个包含 <c>SKILL.md</c> 的文件夹复制到工作区技能目录。</summary>
        SkillImportResult Import(string workspaceRoot, string sourceDirectory);

        /// <summary>把一个包含 <c>SKILL.md</c> 的文件夹复制到技能池。</summary>
        SkillImportResult ImportToPool(string sourceDirectory);

        /// <summary>
        /// 把 ZIP 技能包解压后导入技能池。压缩包根目录或唯一的一级目录里要有 <c>SKILL.md</c>，
        /// 逐条目校验落点，文件数与总大小与文件夹导入同一套上限。
        /// </summary>
        SkillImportResult ImportArchiveToPool(string archivePath);

        /// <summary>目标技能目录里是否有这份池内技能的同名副本。</summary>
        bool IsActivated(SkillDescriptor skill, string targetSkillsDirectory);

        /// <summary>把池内技能复制到目标技能目录（用户级或某个工作区的 <c>.miaowu\skills</c>）。</summary>
        SkillActivationResult Activate(SkillDescriptor skill, string targetSkillsDirectory);

        /// <summary>
        /// 激活到目标目录，并删除 <paramref name="exclusiveDirectories"/> 里的同名副本。
        /// 用户级激活与工作区级激活互斥：激活用户级时传全部工作区的技能目录，
        /// 激活某个工作区时只传用户级目录（多个工作区之间可以同时激活）。
        /// </summary>
        SkillActivationResult ActivateExclusive(
            SkillDescriptor skill,
            string targetSkillsDirectory,
            IEnumerable<string> exclusiveDirectories);

        /// <summary>删除目标技能目录里的同名副本；池内母本不动。</summary>
        SkillActivationResult Deactivate(SkillDescriptor skill, string targetSkillsDirectory);

        /// <summary>
        /// 删除技能池里的母本，以及 <paramref name="copyDirectories"/> 里全部同名副本
        /// （用户级目录 + 各工作区的 <c>.miaowu\skills</c>）。预设技能拒绝删除，
        /// 避免应用下次启动又把它释放回来。
        /// </summary>
        SkillDeleteResult DeleteFromPool(SkillDescriptor skill, IEnumerable<string> copyDirectories);

        /// <summary>按严格 UTF-8 读取正文；不可读时抛出 <see cref="System.IO.InvalidDataException"/>。</summary>
        string ReadBody(SkillDescriptor skill);
    }
}
