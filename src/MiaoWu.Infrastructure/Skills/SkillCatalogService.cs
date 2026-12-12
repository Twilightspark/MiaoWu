using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using MiaoWu.Core.Conversations;
using MiaoWu.Core.Skills;
using MiaoWu.Core.Text;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.Infrastructure.Skills
{
    /// <summary>
    /// 技能目录的扫描与写路径。技能有两种布局：
    /// 文件夹 + <c>SKILL.md</c>（推荐），以及旧式根层 <c>name.md</c>。
    /// 工作区技能优先于用户级技能，同名时后者只记一条覆盖诊断。
    /// </summary>
    public sealed class SkillCatalogService : ISkillCatalogService
    {
        public const string SkillFileName = "SKILL.md";
        public const string StateFileName = "skills.json";
        public const string SchemaVersionKey = "schemaVersion";
        public const string DisabledKey = "disabled";

        private const int MaxBodyBytes = 512 * 1024;
        private const int MaxImportFiles = 200;
        private const long MaxImportBytes = 5 * 1024 * 1024;
        private const int MaxFilesListed = 50;

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private static readonly Regex SkillNamePattern = new Regex(
            "^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private readonly string _userSkillsDirectory;
        private readonly string _skillPoolDirectory;

        public SkillCatalogService(string userSkillsDirectory)
            : this(userSkillsDirectory, null)
        {
        }

        public SkillCatalogService(string userSkillsDirectory, string skillPoolDirectory)
        {
            _userSkillsDirectory = string.IsNullOrWhiteSpace(userSkillsDirectory)
                ? null
                : Path.GetFullPath(userSkillsDirectory);
            _skillPoolDirectory = string.IsNullOrWhiteSpace(skillPoolDirectory)
                ? null
                : Path.GetFullPath(skillPoolDirectory);
        }

        /// <summary>用户级技能目录；没有配置时只扫描工作区技能。</summary>
        public string UserSkillsDirectory
        {
            get { return _userSkillsDirectory ?? string.Empty; }
        }

        /// <summary>技能池目录；没有配置时能力市场没有可展示的技能。</summary>
        public string SkillPoolDirectory
        {
            get { return _skillPoolDirectory ?? string.Empty; }
        }

        public SkillCatalog Load(string workspaceRoot)
        {
            var catalog = new SkillCatalog(workspaceRoot);
            var diagnostics = new List<SkillDiagnostic>();
            var merged = new List<SkillDescriptor>();

            string workspaceSkills = null;
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                try
                {
                    workspaceSkills = AgentWorkspaceLayout.GetSkillsDirectory(workspaceRoot);
                }
                catch (Exception exception)
                {
                    diagnostics.Add(new SkillDiagnostic(
                        SkillDiagnosticLevel.Error,
                        "skill.workspace",
                        "工作区路径不可用：" + exception.Message));
                }
            }

            List<string> disabled = LoadDisabled(workspaceRoot, diagnostics);
            var seen = new Dictionary<string, SkillDescriptor>(StringComparer.OrdinalIgnoreCase);

            AddDirectory(merged, seen, diagnostics, workspaceSkills, SkillSource.Workspace);
            AddDirectory(merged, seen, diagnostics, _userSkillsDirectory, SkillSource.User);

            var enabled = new HashSet<string>(disabled, StringComparer.OrdinalIgnoreCase);
            foreach (SkillDescriptor skill in merged)
            {
                skill.IsEnabled = !enabled.Contains(skill.Name);
            }

            merged.Sort(CompareSkills);

            catalog.Skills = merged;
            catalog.Diagnostics = diagnostics;
            catalog.Disabled = disabled;
            catalog.ScannedAt = DateTimeOffset.Now;
            return catalog;
        }

        /// <summary>
        /// 扫描技能池。池内技能不参与工作区停用名单；只按用户级技能目录标出是否已激活。
        /// 能力市场只读这一层，所以没有工作区也能列出全部技能。
        /// </summary>
        public SkillCatalog LoadPool()
        {
            var catalog = new SkillCatalog(null);
            var diagnostics = new List<SkillDiagnostic>();
            var skills = new List<SkillDescriptor>();
            var seen = new Dictionary<string, SkillDescriptor>(StringComparer.OrdinalIgnoreCase);

            AddDirectory(skills, seen, diagnostics, _skillPoolDirectory, SkillSource.Pool);
            foreach (SkillDescriptor skill in skills)
            {
                skill.IsEnabled = true;
                skill.IsUserActivated = IsActivated(skill, _userSkillsDirectory);
            }

            // 电脑操作是安全敏感能力：唯一激活入口是设置页，能力市场不展示。
            skills.RemoveAll(skill => skill != null && PresetSkills.IsHiddenFromMarket(skill.Name));

            skills.Sort(CompareSkills);

            catalog.Skills = skills;
            catalog.Diagnostics = diagnostics;
            catalog.Disabled = new List<string>();
            catalog.ScannedAt = DateTimeOffset.Now;
            return catalog;
        }

        public bool SetEnabled(string workspaceRoot, string name, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(name)
                || !SkillNamePattern.IsMatch(name.Trim().ToLowerInvariant()))
            {
                return false;
            }

            string normalized = name.Trim().ToLowerInvariant();
            List<string> disabled = LoadDisabled(workspaceRoot, null);
            var set = new HashSet<string>(disabled, StringComparer.OrdinalIgnoreCase);
            if (enabled)
            {
                set.Remove(normalized);
            }
            else
            {
                set.Add(normalized);
            }

            // 状态没变就不要写：删除技能后的清理会遍历全部工作区，
            // 不应给本来没有 skills.json 的工作区凭空创建一份空名单。
            if (set.Count == disabled.Count)
            {
                bool unchanged = true;
                foreach (string item in disabled)
                {
                    if (!set.Contains(item))
                    {
                        unchanged = false;
                        break;
                    }
                }

                if (unchanged)
                {
                    return true;
                }
            }

            return WriteDisabled(workspaceRoot, set);
        }

        public SkillImportResult Import(string workspaceRoot, string sourceDirectory)
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                return new SkillImportResult
                {
                    Status = SkillImportStatus.NoWorkspace,
                    Message = "先选择一个工作区，再导入技能。"
                };
            }

            return ImportCore(workspaceRoot, sourceDirectory, false);
        }

        /// <summary>导入到技能池：不需要工作区，所有工作区共享这一份母本。</summary>
        public SkillImportResult ImportToPool(string sourceDirectory)
        {
            return ImportCore(null, sourceDirectory, true);
        }

        /// <summary>
        /// 导入 ZIP 技能包：解压到临时目录（逐条目校验落点、文件数与总大小），
        /// 找到唯一的技能根目录（含 <c>SKILL.md</c>）后走文件夹导入，最后清掉临时目录。
        /// </summary>
        public SkillImportResult ImportArchiveToPool(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            {
                return new SkillImportResult
                {
                    Status = SkillImportStatus.InvalidSource,
                    Message = "选择的压缩包不存在。"
                };
            }

            if (!archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return new SkillImportResult
                {
                    Status = SkillImportStatus.InvalidSource,
                    Message = "只支持 .zip 技能包。"
                };
            }

            string temp = Path.Combine(
                Path.GetTempPath(),
                "miaowu-skill-import-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temp);
                ExtractSafely(archivePath, temp);

                List<string> roots = FindSkillRoots(temp);
                if (roots.Count == 0)
                {
                    return new SkillImportResult
                    {
                        Status = SkillImportStatus.InvalidSource,
                        Message = "压缩包里没有找到 SKILL.md。请把 SKILL.md 放在压缩包根目录或唯一的一级文件夹里。"
                    };
                }

                if (roots.Count > 1)
                {
                    return new SkillImportResult
                    {
                        Status = SkillImportStatus.InvalidSource,
                        Message = "压缩包里有多个 SKILL.md，请一次只打包一个技能。"
                    };
                }

                return ImportCore(null, roots[0], true);
            }
            catch (Exception exception) when (
                exception is InvalidDataException
                || exception is IOException
                || exception is UnauthorizedAccessException
                || exception is ArgumentException
                || exception is NotSupportedException)
            {
                return new SkillImportResult
                {
                    Status = SkillImportStatus.Failed,
                    Message = "读取压缩包失败：" + exception.Message
                };
            }
            finally
            {
                TryDeleteDirectory(temp);
            }
        }

        /// <summary>
        /// 解压并逐个条目校验落点：拒绝根路径、盘符与 <c>..</c>，跳过 <c>__MACOSX</c> 与目录条目；
        /// 文件数 / 总大小超限或任何越界条目都整包放弃。
        /// </summary>
        private static void ExtractSafely(string archivePath, string targetDirectory)
        {
            string root = Path.GetFullPath(targetDirectory)
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            using (ZipArchive archive = ZipFile.OpenRead(archivePath))
            {
                int fileCount = 0;
                long totalBytes = 0;
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (entry.FullName.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)
                        || entry.FullName.StartsWith("__MACOSX\\", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (string.IsNullOrEmpty(entry.Name)
                        && (entry.FullName.EndsWith("/", StringComparison.Ordinal)
                            || entry.FullName.EndsWith("\\", StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    fileCount++;
                    totalBytes += entry.Length;
                    if (fileCount > MaxImportFiles || totalBytes > MaxImportBytes)
                    {
                        throw new InvalidDataException(
                            "技能包太大（最多 " + MaxImportFiles + " 个文件 / 5 MB）。");
                    }

                    string destination = Path.GetFullPath(Path.Combine(root, entry.FullName));
                    if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("技能包里的条目越界：" + entry.FullName);
                    }

                    string parent = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    entry.ExtractToFile(destination, true);
                }
            }
        }

        /// <summary>找出解压目录里含 SKILL.md 的文件夹；最多返回两个（用来判断“有多个技能”）。</summary>
        private static List<string> FindSkillRoots(string directory)
        {
            var roots = new List<string>();
            foreach (string file in Directory.GetFiles(directory, SkillFileName, SearchOption.AllDirectories))
            {
                string relative = file.Substring(directory.Length)
                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (relative.StartsWith("__MACOSX", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string parent = Path.GetDirectoryName(file);
                if (string.IsNullOrEmpty(parent))
                {
                    continue;
                }

                bool known = false;
                for (int i = 0; i < roots.Count; i++)
                {
                    if (string.Equals(roots[i], parent, StringComparison.OrdinalIgnoreCase))
                    {
                        known = true;
                        break;
                    }
                }

                if (!known)
                {
                    roots.Add(parent);
                    if (roots.Count > 1)
                    {
                        break;
                    }
                }
            }

            return roots;
        }

        private SkillImportResult ImportCore(string workspaceRoot, string sourceDirectory, bool toPool)
        {
            if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
            {
                return new SkillImportResult
                {
                    Status = SkillImportStatus.InvalidSource,
                    Message = "选择的文件夹不存在。"
                };
            }

            string source;
            string skillsRoot;
            try
            {
                source = Path.GetFullPath(sourceDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string root = toPool
                    ? _skillPoolDirectory
                    : AgentWorkspaceLayout.GetSkillsDirectory(workspaceRoot);
                if (string.IsNullOrWhiteSpace(root))
                {
                    return new SkillImportResult
                    {
                        Status = SkillImportStatus.Failed,
                        Message = toPool ? "技能池目录不可用。" : "技能目录不可用。"
                    };
                }

                skillsRoot = Path.GetFullPath(root)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception exception)
            {
                return new SkillImportResult
                {
                    Status = SkillImportStatus.Failed,
                    Message = "路径不可用：" + exception.Message
                };
            }

            string bodyPath = Path.Combine(source, SkillFileName);
            if (!File.Exists(bodyPath))
            {
                return new SkillImportResult
                {
                    Status = SkillImportStatus.InvalidSource,
                    Message = "这个文件夹里没有 SKILL.md。请选择技能文件夹本身。"
                };
            }

            string name = NormalizeImportName(ParseFrontMatter(ReadTextOrEmpty(bodyPath)).Name, Path.GetFileName(source));
            if (!SkillNamePattern.IsMatch(name))
            {
                return new SkillImportResult
                {
                    Status = SkillImportStatus.InvalidSource,
                    Message = "技能名称只能使用小写字母、数字与连字符（例如 pdf-tools）。"
                };
            }

            string target = Path.GetFullPath(Path.Combine(skillsRoot, name));
            if (!IsInside(skillsRoot, target))
            {
                return new SkillImportResult
                {
                    Status = SkillImportStatus.Failed,
                    Message = "技能目录不可用。"
                };
            }

            if (Directory.Exists(target) || File.Exists(target))
            {
                return new SkillImportResult
                {
                    Status = SkillImportStatus.Conflict,
                    Name = name,
                    Message = "已存在同名技能「" + name + "」。先删除原技能或换一个名称。"
                };
            }

            int fileCount = 0;
            long totalBytes = 0;
            List<string> files;
            try
            {
                files = Directory.GetFiles(source, "*", SearchOption.AllDirectories).ToList();
                foreach (string file in files)
                {
                    var info = new FileInfo(file);
                    fileCount++;
                    totalBytes += info.Length;
                }
            }
            catch (Exception exception)
            {
                return new SkillImportResult
                {
                    Status = SkillImportStatus.Failed,
                    Message = "读取技能文件夹失败：" + exception.Message
                };
            }

            if (fileCount > MaxImportFiles || totalBytes > MaxImportBytes)
            {
                return new SkillImportResult
                {
                    Status = SkillImportStatus.Failed,
                    Message = "技能文件夹太大（最多 " + MaxImportFiles + " 个文件 / 5 MB）。"
                };
            }

            try
            {
                Directory.CreateDirectory(skillsRoot);
                Directory.CreateDirectory(target);
                foreach (string file in files)
                {
                    string relative = file.Substring(source.Length)
                        .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string destination = Path.GetFullPath(Path.Combine(target, relative));
                    if (!IsInside(target, destination))
                    {
                        continue;
                    }

                    string parent = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    File.Copy(file, destination, false);
                }
            }
            catch (Exception exception)
            {
                TryDeleteDirectory(target);
                return new SkillImportResult
                {
                    Status = SkillImportStatus.Failed,
                    Name = name,
                    Message = "导入失败：" + exception.Message
                };
            }

            SkillDescriptor imported = (toPool ? LoadPool() : Load(workspaceRoot)).Skills
                .FirstOrDefault(skill => string.Equals(skill.Name, name, StringComparison.OrdinalIgnoreCase)
                    && skill.Source == (toPool ? SkillSource.Pool : SkillSource.Workspace));

            return new SkillImportResult
            {
                Status = SkillImportStatus.Imported,
                Name = name,
                Skill = imported,
                Message = toPool ? "已导入技能池「" + name + "」。" : "已导入「" + name + "」。"
            };
        }

        public bool IsActivated(SkillDescriptor skill, string targetSkillsDirectory)
        {
            string name = NormalizeActivationName(skill);
            string target;
            if (name == null
                || !TryResolveActivationTarget(skill, targetSkillsDirectory, name, out target))
            {
                return false;
            }

            return Directory.Exists(target) || File.Exists(target);
        }

        public SkillActivationResult Activate(SkillDescriptor skill, string targetSkillsDirectory)
        {
            string name = NormalizeActivationName(skill);
            if (skill == null || name == null)
            {
                return new SkillActivationResult
                {
                    Status = SkillActivationStatus.Failed,
                    Message = "技能名称不能用作目录名。"
                };
            }

            if (!skill.IsValid)
            {
                return new SkillActivationResult
                {
                    Status = SkillActivationStatus.Failed,
                    Name = name,
                    Message = "技能无法加载，不能激活。"
                };
            }

            string target;
            if (!TryResolveActivationTarget(skill, targetSkillsDirectory, name, out target))
            {
                return new SkillActivationResult
                {
                    Status = SkillActivationStatus.Failed,
                    Name = name,
                    Message = "目标技能目录不可用。"
                };
            }

            if (Directory.Exists(target) || File.Exists(target))
            {
                return new SkillActivationResult
                {
                    Status = SkillActivationStatus.AlreadyActive,
                    Name = name,
                    Message = "目标技能目录里已经有「" + name + "」。"
                };
            }

            try
            {
                string targetRoot = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(targetRoot))
                {
                    Directory.CreateDirectory(targetRoot);
                }

                if (skill.IsLegacy)
                {
                    File.Copy(skill.BodyPath, target, false);
                }
                else
                {
                    CopySkillFolder(skill, target);
                }
            }
            catch (Exception exception)
            {
                TryDeleteDirectory(target);
                TryDeleteFile(target);
                return new SkillActivationResult
                {
                    Status = SkillActivationStatus.Failed,
                    Name = name,
                    Message = "激活失败：" + exception.Message
                };
            }

            return new SkillActivationResult
            {
                Status = SkillActivationStatus.Activated,
                Name = name,
                Message = "已激活「" + name + "」。"
            };
        }

        public SkillActivationResult ActivateExclusive(
            SkillDescriptor skill,
            string targetSkillsDirectory,
            IEnumerable<string> exclusiveDirectories)
        {
            SkillActivationResult result = Activate(skill, targetSkillsDirectory);
            if (result.Status != SkillActivationStatus.Activated
                && result.Status != SkillActivationStatus.AlreadyActive)
            {
                // 目标没激活成功就不要再动别处，否则会让技能彻底消失。
                return result;
            }

            if (exclusiveDirectories == null)
            {
                return result;
            }

            string normalizedTarget = TryNormalizeDirectory(targetSkillsDirectory);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string directory in exclusiveDirectories)
            {
                string normalized = TryNormalizeDirectory(directory);
                if (normalized == null)
                {
                    continue;
                }

                if (normalizedTarget != null
                    && string.Equals(normalized, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!seen.Add(normalized))
                {
                    continue;
                }

                SkillActivationResult removal = Deactivate(skill, normalized);
                if (removal.Status == SkillActivationStatus.Deactivated)
                {
                    result.ExclusiveCopiesRemoved++;
                }
                else if (removal.Status == SkillActivationStatus.Failed)
                {
                    result.ExclusiveRemovalFailures++;
                }
            }

            return result;
        }

        private static string TryNormalizeDirectory(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return null;
            }

            try
            {
                return Path.GetFullPath(directory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception)
            {
                return null;
            }
        }

        public SkillActivationResult Deactivate(SkillDescriptor skill, string targetSkillsDirectory)
        {
            string name = NormalizeActivationName(skill);
            string target;
            if (skill == null || name == null
                || !TryResolveActivationTarget(skill, targetSkillsDirectory, name, out target))
            {
                return new SkillActivationResult
                {
                    Status = SkillActivationStatus.Failed,
                    Message = "目标技能目录不可用。"
                };
            }

            bool hasDirectory = Directory.Exists(target);
            bool hasFile = File.Exists(target);
            if (!hasDirectory && !hasFile)
            {
                return new SkillActivationResult
                {
                    Status = SkillActivationStatus.NotActive,
                    Name = name,
                    Message = "目标技能目录里没有「" + name + "」。"
                };
            }

            try
            {
                if (hasDirectory)
                {
                    Directory.Delete(target, true);
                }

                if (hasFile)
                {
                    File.Delete(target);
                }
            }
            catch (Exception exception)
            {
                return new SkillActivationResult
                {
                    Status = SkillActivationStatus.Failed,
                    Name = name,
                    Message = "取消激活失败：" + exception.Message
                };
            }

            return new SkillActivationResult
            {
                Status = SkillActivationStatus.Deactivated,
                Name = name,
                Message = "已取消激活「" + name + "」。"
            };
        }

        public SkillDeleteResult DeleteFromPool(SkillDescriptor skill, IEnumerable<string> copyDirectories)
        {
            if (skill == null)
            {
                return new SkillDeleteResult
                {
                    Status = SkillDeleteStatus.InvalidSource,
                    Message = "技能不存在。"
                };
            }

            if (skill.Source != SkillSource.Pool)
            {
                return new SkillDeleteResult
                {
                    Status = SkillDeleteStatus.InvalidSource,
                    Name = skill.Name,
                    Message = "只能删除技能池里的技能。"
                };
            }

            if (skill.IsPreset)
            {
                return new SkillDeleteResult
                {
                    Status = SkillDeleteStatus.PresetSkill,
                    Name = skill.Name,
                    Message = "预设技能随应用提供，不能删除；可以在技能详情里停用它。"
                };
            }

            string name = NormalizeActivationName(skill);
            string master;
            if (name == null
                || string.IsNullOrWhiteSpace(SkillPoolDirectory)
                || !TryResolveActivationTarget(skill, SkillPoolDirectory, name, out master))
            {
                return new SkillDeleteResult
                {
                    Status = SkillDeleteStatus.Failed,
                    Name = name,
                    Message = "技能池目录不可用。"
                };
            }

            // 用户级与各工作区的同名副本一起清掉，避免母本删了、模型还能从副本加载。
            var targets = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { master };
            if (copyDirectories != null)
            {
                foreach (string directory in copyDirectories)
                {
                    string target;
                    if (TryResolveActivationTarget(skill, directory, name, out target) && seen.Add(target))
                    {
                        targets.Add(target);
                    }
                }
            }

            string failure = null;
            try
            {
                RemoveSkillPath(master);
            }
            catch (Exception exception)
            {
                failure = exception.Message;
            }

            int removedCopies = 0;
            int copyFailures = 0;
            foreach (string target in targets)
            {
                try
                {
                    if (RemoveSkillPath(target))
                    {
                        removedCopies++;
                    }
                }
                catch (Exception)
                {
                    copyFailures++;
                }
            }

            if (Directory.Exists(master) || File.Exists(master))
            {
                return new SkillDeleteResult
                {
                    Status = SkillDeleteStatus.Failed,
                    Name = name,
                    RemovedCopies = removedCopies,
                    Message = "删除失败：" + (string.IsNullOrWhiteSpace(failure) ? "技能池目录不可写。" : failure)
                };
            }

            if (copyFailures > 0)
            {
                return new SkillDeleteResult
                {
                    Status = SkillDeleteStatus.Failed,
                    Name = name,
                    RemovedCopies = removedCopies,
                    Message = "已从技能池删除，但另有 " + copyFailures + " 处已激活副本未能删除，请手动检查技能目录。"
                };
            }

            return new SkillDeleteResult
            {
                Status = SkillDeleteStatus.Deleted,
                Name = name,
                RemovedCopies = removedCopies,
                Message = removedCopies > 0
                    ? "已删除「" + name + "」，并清理 " + removedCopies + " 处已激活副本。"
                    : "已删除「" + name + "」。"
            };
        }

        private static bool RemoveSkillPath(string path)
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
                return true;
            }

            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }

            return false;
        }

        private void CopySkillFolder(SkillDescriptor skill, string target)
        {
            string sourceRoot = skill.DirectoryPath;
            if (string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot))
            {
                Directory.CreateDirectory(target);
                File.Copy(skill.BodyPath, Path.Combine(target, SkillFileName), false);
                return;
            }

            string normalizedSource = Path.GetFullPath(sourceRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string[] files = Directory.GetFiles(normalizedSource, "*", SearchOption.AllDirectories);
            if (files.Length > MaxImportFiles)
            {
                throw new InvalidDataException("技能文件夹太大（最多 " + MaxImportFiles + " 个文件）。");
            }

            long totalBytes = 0;
            foreach (string file in files)
            {
                totalBytes += new FileInfo(file).Length;
                if (totalBytes > MaxImportBytes)
                {
                    throw new InvalidDataException("技能文件夹太大（最多 5 MB）。");
                }
            }

            Directory.CreateDirectory(target);
            foreach (string file in files)
            {
                string relative = file.Substring(normalizedSource.Length)
                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string destination = Path.GetFullPath(Path.Combine(target, relative));
                if (!IsInside(target, destination))
                {
                    continue;
                }

                string parent = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                File.Copy(file, destination, false);
            }
        }

        private static string NormalizeActivationName(SkillDescriptor skill)
        {
            if (skill == null || string.IsNullOrWhiteSpace(skill.Name))
            {
                return null;
            }

            string name = skill.Name.Trim().ToLowerInvariant();
            return SkillNamePattern.IsMatch(name) ? name : null;
        }

        private static bool TryResolveActivationTarget(
            SkillDescriptor skill,
            string targetSkillsDirectory,
            string name,
            out string target)
        {
            target = null;
            if (string.IsNullOrWhiteSpace(targetSkillsDirectory))
            {
                return false;
            }

            try
            {
                string root = Path.GetFullPath(targetSkillsDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string leaf = skill != null && skill.IsLegacy ? name + ".md" : name;
                string full = Path.GetFullPath(Path.Combine(root, leaf));
                if (!IsInside(root, full))
                {
                    return false;
                }

                target = full;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }

        public string ReadBody(SkillDescriptor skill)
        {
            if (skill == null || string.IsNullOrWhiteSpace(skill.BodyPath) || !File.Exists(skill.BodyPath))
            {
                throw new InvalidDataException("技能正文不存在。");
            }

            var info = new FileInfo(skill.BodyPath);
            if (info.Length > MaxBodyBytes)
            {
                throw new InvalidDataException("技能正文超过 512 KB，请在编辑器中打开。");
            }

            byte[] bytes = File.ReadAllBytes(skill.BodyPath);
            Utf8TextInfo text = Utf8Text.Read(bytes);
            if (!text.IsValid)
            {
                throw new InvalidDataException("不是 UTF-8 文本。");
            }

            return text.Text.TrimEnd();
        }

        /// <summary>
        /// 读取技能文件夹里的一个参考文件（例如 <c>references/tools.md</c>）。
        /// 路径必须是技能文件夹内部的相对路径：拒绝 <c>..</c>、绝对路径、UNC / 设备路径、
        /// 盘符与 ADS，拒绝重解析点，目标必须存在且是 ≤ 512 KB 的 UTF-8 文本。
        /// 越界或不是文本抛 <see cref="InvalidDataException"/>，文件不存在抛
        /// <see cref="FileNotFoundException"/>，由工具层转成结构化错误码。
        /// </summary>
        public string ReadBody(SkillDescriptor skill, string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                return ReadBody(skill);
            }

            if (skill == null)
            {
                throw new InvalidDataException("技能不存在。");
            }

            string root = skill.DirectoryPath;
            if (string.IsNullOrWhiteSpace(root))
            {
                throw new InvalidDataException("这个技能没有可读取的参考文件目录。");
            }

            string relative = relativePath.Trim();
            if (relative.IndexOf('\0') >= 0)
            {
                throw new InvalidDataException("路径里不能包含空字符。");
            }

            if (relative.StartsWith("\\\\", StringComparison.Ordinal)
                || relative.StartsWith("//", StringComparison.Ordinal))
            {
                throw new InvalidDataException("只接受技能文件夹内的相对路径。");
            }

            // 冒号覆盖盘符、NTFS 数据流与设备写法；技能内的参考文件用不到这些。
            if (relative.IndexOf(':') >= 0 || Path.IsPathRooted(relative))
            {
                throw new InvalidDataException("只接受技能文件夹内的相对路径。");
            }

            string[] segments = relative.Split(new[] { '\\', '/' }, StringSplitOptions.None);
            var cleaned = new StringBuilder(relative.Length);
            foreach (string segment in segments)
            {
                string part = segment.Trim();
                if (part.Length == 0)
                {
                    throw new InvalidDataException("路径里不能有空目录名。");
                }

                if (part == "." || part == "..")
                {
                    throw new InvalidDataException("路径里不能包含 . 或 .. 片段。");
                }

                if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    throw new InvalidDataException("路径包含非法字符。");
                }

                if (cleaned.Length > 0)
                {
                    cleaned.Append(Path.DirectorySeparatorChar);
                }

                cleaned.Append(part);
            }

            string normalizedRoot = Path.GetFullPath(root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string full = Path.GetFullPath(Path.Combine(normalizedRoot, cleaned.ToString()));
            if (!IsInside(normalizedRoot, full) || string.Equals(full, normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("路径越出了技能文件夹。");
            }

            if (!File.Exists(full))
            {
                throw new FileNotFoundException("技能文件不存在。", relative);
            }

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(full);
            }
            catch (Exception)
            {
                throw new InvalidDataException("技能文件读不出来。");
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException("技能文件不能是链接或重解析点。");
            }

            var info = new FileInfo(full);
            if (info.Length > MaxBodyBytes)
            {
                throw new InvalidDataException("技能文件超过 512 KB，请在编辑器中打开。");
            }

            byte[] bytes = File.ReadAllBytes(full);
            Utf8TextInfo text = Utf8Text.Read(bytes);
            if (!text.IsValid)
            {
                throw new InvalidDataException("不是 UTF-8 文本。");
            }

            return text.Text.TrimEnd();
        }

        private void AddDirectory(
            List<SkillDescriptor> skills,
            Dictionary<string, SkillDescriptor> seen,
            List<SkillDiagnostic> diagnostics,
            string directory,
            SkillSource source)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return;
            }

            try
            {
                string[] folders = Directory.GetDirectories(directory);
                Array.Sort(folders, StringComparer.OrdinalIgnoreCase);
                foreach (string folder in folders)
                {
                    string body = Path.Combine(folder, SkillFileName);
                    if (!File.Exists(body))
                    {
                        continue;
                    }

                    AddSkill(skills, seen, diagnostics, folder, body, source, false);
                }

                string[] files = Directory.GetFiles(directory, "*.md", SearchOption.TopDirectoryOnly);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string file in files)
                {
                    if (string.Equals(Path.GetFileName(file), SkillFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    AddSkill(skills, seen, diagnostics, null, file, source, true);
                }
            }
            catch (Exception exception)
            {
                diagnostics.Add(new SkillDiagnostic(
                    SkillDiagnosticLevel.Error,
                    "skill.scan",
                    "读取技能目录失败：" + exception.Message,
                    directory));
            }
        }

        private static void AddSkill(
            List<SkillDescriptor> skills,
            Dictionary<string, SkillDescriptor> seen,
            List<SkillDiagnostic> diagnostics,
            string directory,
            string bodyPath,
            SkillSource source,
            bool legacy)
        {
            SkillDescriptor skill = ReadSkill(directory, bodyPath, source, legacy);
            SkillDescriptor existing;
            if (seen.TryGetValue(skill.Name, out existing))
            {
                string message = source == SkillSource.User
                    ? "同名用户级技能被工作区技能覆盖。"
                    : "同名技能被覆盖。";

                var merged = new List<SkillDiagnostic>(existing.Diagnostics ?? new SkillDiagnostic[0])
                {
                    new SkillDiagnostic(
                        SkillDiagnosticLevel.Warning,
                        "skill.duplicate",
                        message,
                        bodyPath)
                };
                existing.Diagnostics = merged;
                diagnostics.Add(new SkillDiagnostic(
                    SkillDiagnosticLevel.Warning,
                    "skill.duplicate",
                    "「" + skill.Name + "」被覆盖：" + bodyPath));
                return;
            }

            seen[skill.Name] = skill;
            skills.Add(skill);
            if (!skill.IsValid)
            {
                diagnostics.Add(new SkillDiagnostic(
                    SkillDiagnosticLevel.Error,
                    "skill.invalid",
                    skill.Name + "：" + (skill.InvalidReason ?? "无法加载"),
                    bodyPath));
            }

            foreach (SkillDiagnostic diagnostic in skill.Diagnostics ?? new SkillDiagnostic[0])
            {
                diagnostics.Add(diagnostic);
            }
        }

        private static SkillDescriptor ReadSkill(
            string directory,
            string bodyPath,
            SkillSource source,
            bool legacy)
        {
            string fallbackName = legacy
                ? Path.GetFileNameWithoutExtension(bodyPath)
                : new DirectoryInfo(directory).Name;

            var skill = new SkillDescriptor
            {
                Name = fallbackName,
                Source = source,
                BodyPath = bodyPath,
                DirectoryPath = directory,
                IsLegacy = legacy,
                IsPreset = !legacy
                    && !string.IsNullOrWhiteSpace(directory)
                    && File.Exists(Path.Combine(directory, SkillDescriptor.PresetMarkerFileName)),
                IsValid = false,
                Diagnostics = new List<SkillDiagnostic>()
            };

            try
            {
                var info = new FileInfo(bodyPath);
                skill.UpdatedAt = new DateTimeOffset(info.LastWriteTime);
                skill.SizeBytes = info.Length;

                byte[] bytes = File.ReadAllBytes(bodyPath);
                Utf8TextInfo text = Utf8Text.Read(bytes);
                if (!text.IsValid)
                {
                    skill.InvalidReason = "不是 UTF-8 文本";
                    return skill;
                }

                skill.LineCount = TextLines.Count(text.Text);
                FrontMatter front = ParseFrontMatter(text.Text);
                if (!string.IsNullOrWhiteSpace(front.Name))
                {
                    skill.Name = front.Name.Trim();
                }

                skill.Description = string.IsNullOrWhiteSpace(front.Description)
                    ? ExtractDescription(text.Text)
                    : front.Description.Trim();

                if (string.IsNullOrWhiteSpace(skill.Name))
                {
                    skill.InvalidReason = "缺少名称";
                    return skill;
                }

                if (string.IsNullOrWhiteSpace(skill.Description))
                {
                    skill.InvalidReason = "缺少 description";
                    return skill;
                }

                if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                {
                    skill.Files = ListFiles(directory);
                }
                else
                {
                    skill.Files = new List<SkillFileEntry>
                    {
                        new SkillFileEntry(Path.GetFileName(bodyPath), bodyPath, skill.SizeBytes)
                    };
                }

                skill.IsValid = true;
            }
            catch (Exception exception)
            {
                skill.InvalidReason = exception.Message;
                skill.Diagnostics = new List<SkillDiagnostic>
                {
                    new SkillDiagnostic(
                        SkillDiagnosticLevel.Error,
                        "skill.read",
                        "读取失败：" + exception.Message,
                        bodyPath)
                };
            }

            return skill;
        }

        private static IReadOnlyList<SkillFileEntry> ListFiles(string directory)
        {
            var files = new List<SkillFileEntry>();
            try
            {
                string root = Path.GetFullPath(directory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string[] all = Directory.GetFiles(directory, "*", SearchOption.AllDirectories);
                Array.Sort(all, CompareSkillFiles);
                foreach (string file in all)
                {
                    if (files.Count >= MaxFilesListed)
                    {
                        break;
                    }

                    string full = Path.GetFullPath(file);
                    if (!IsInside(root, full))
                    {
                        continue;
                    }

                    string relative = full.Substring(root.Length)
                        .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var info = new FileInfo(full);
                    files.Add(new SkillFileEntry(relative, full, info.Length));
                }
            }
            catch (Exception)
            {
            }

            return files;
        }

        private static List<string> LoadDisabled(string workspaceRoot, List<SkillDiagnostic> diagnostics)
        {
            var disabled = new List<string>();
            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                return disabled;
            }

            string path;
            try
            {
                path = Path.Combine(AgentWorkspaceLayout.GetAgentDirectory(workspaceRoot), StateFileName);
            }
            catch (Exception)
            {
                return disabled;
            }

            if (!File.Exists(path))
            {
                return disabled;
            }

            try
            {
                JsonValue root = JsonParser.Parse(File.ReadAllText(path, Utf8NoBom));
                JsonValue list = root == null ? null : root.Get(DisabledKey);
                if (list == null || list.Kind != JsonKind.Array)
                {
                    if (diagnostics != null)
                    {
                        diagnostics.Add(new SkillDiagnostic(
                            SkillDiagnosticLevel.Warning,
                            "skill.state",
                            "技能启用状态格式不完整，已按全部启用处理。",
                            path));
                    }

                    return disabled;
                }

                foreach (JsonValue item in list.Items)
                {
                    string name = item == null ? null : item.AsString(null);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        disabled.Add(name.Trim().ToLowerInvariant());
                    }
                }
            }
            catch (Exception exception)
            {
                if (diagnostics != null)
                {
                    diagnostics.Add(new SkillDiagnostic(
                        SkillDiagnosticLevel.Warning,
                        "skill.state",
                        "技能启用状态读取失败，已按全部启用处理：" + exception.Message,
                        path));
                }
            }

            return disabled;
        }

        private static bool WriteDisabled(string workspaceRoot, HashSet<string> disabled)
        {
            try
            {
                string agent = AgentWorkspaceLayout.GetAgentDirectory(workspaceRoot);
                Directory.CreateDirectory(agent);
                string path = Path.Combine(agent, StateFileName);

                JsonValue root = JsonValue.NewObject();
                root[SchemaVersionKey] = JsonValue.From(1);
                JsonValue list = JsonValue.NewArray();
                foreach (string name in disabled.OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(JsonValue.From(name));
                }

                root[DisabledKey] = list;
                string text = JsonWriter.WriteIndented(root) + "\n";
                string temp = path + ".tmp";
                File.WriteAllText(temp, text, Utf8NoBom);
                if (File.Exists(path))
                {
                    try
                    {
                        File.Replace(temp, path, null);
                    }
                    catch (Exception)
                    {
                        File.Copy(temp, path, true);
                        File.Delete(temp);
                    }
                }
                else
                {
                    File.Move(temp, path);
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static int CompareSkillFiles(string left, string right)
        {
            bool leftBody = string.Equals(Path.GetFileName(left), SkillFileName, StringComparison.OrdinalIgnoreCase);
            bool rightBody = string.Equals(Path.GetFileName(right), SkillFileName, StringComparison.OrdinalIgnoreCase);
            if (leftBody != rightBody)
            {
                return leftBody ? -1 : 1;
            }

            return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
        }

        private static int CompareSkills(SkillDescriptor left, SkillDescriptor right)
        {            if (left.IsValid != right.IsValid)
            {
                return left.IsValid ? -1 : 1;
            }

            if (left.Source != right.Source)
            {
                return ((int)left.Source).CompareTo((int)right.Source);
            }

            return string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeImportName(string frontMatterName, string folderName)
        {
            string value = string.IsNullOrWhiteSpace(frontMatterName) ? folderName : frontMatterName;
            value = (value ?? string.Empty).Trim().ToLowerInvariant();
            var builder = new StringBuilder(value.Length);
            foreach (char character in value)
            {
                if ((character >= 'a' && character <= 'z') || (character >= '0' && character <= '9'))
                {
                    builder.Append(character);
                }
                else if (character == '-' || character == '_' || character == ' ' || character == '.')
                {
                    if (builder.Length > 0 && builder[builder.Length - 1] != '-')
                    {
                        builder.Append('-');
                    }
                }
            }

            return builder.ToString().Trim('-');
        }

        private static bool IsInside(string root, string candidate)
        {
            string prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static void TryDeleteDirectory(string directory)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, true);
                }
            }
            catch (Exception)
            {
            }
        }

        private static string ReadTextOrEmpty(string path)
        {
            try
            {
                Utf8TextInfo text = Utf8Text.Read(File.ReadAllBytes(path));
                return text.IsValid ? text.Text : string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }


        private sealed class FrontMatter
        {
            public string Name;
            public string Description;
        }

        private static FrontMatter ParseFrontMatter(string text)
        {
            var result = new FrontMatter();
            if (string.IsNullOrEmpty(text))
            {
                return result;
            }

            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] lines = normalized.Split('\n');
            if (lines.Length == 0 || lines[0].Trim() != "---")
            {
                return result;
            }

            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Trim() == "---")
                {
                    break;
                }

                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string key = line.Substring(0, colon).Trim();
                string value = line.Substring(colon + 1).Trim().Trim('"', '\'');
                if (string.Equals(key, "name", StringComparison.OrdinalIgnoreCase))
                {
                    result.Name = value;
                }
                else if (string.Equals(key, "description", StringComparison.OrdinalIgnoreCase))
                {
                    result.Description = value;
                }
            }

            return result;
        }

        private static string ExtractDescription(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] lines = normalized.Split('\n');
            bool inFrontMatter = false;
            bool frontMatterDone = false;
            for (int i = 0; i < lines.Length && i < 80; i++)
            {
                string line = lines[i].Trim();
                if (i == 0 && line == "---")
                {
                    inFrontMatter = true;
                    continue;
                }

                if (inFrontMatter)
                {
                    if (line == "---")
                    {
                        inFrontMatter = false;
                        frontMatterDone = true;
                    }

                    continue;
                }

                if (!frontMatterDone && i > 0 && line == "---")
                {
                    frontMatterDone = true;
                    continue;
                }

                if (line.Length == 0 || line == "---" || line.StartsWith("```", StringComparison.Ordinal))
                {
                    continue;
                }

                string cleaned = line.TrimStart('#', '-', '*', '>', ' ').Trim();
                if (cleaned.Length == 0)
                {
                    continue;
                }

                return cleaned.Length <= 200 ? cleaned : cleaned.Substring(0, 200) + "…";
            }

            return string.Empty;
        }
    }
}
