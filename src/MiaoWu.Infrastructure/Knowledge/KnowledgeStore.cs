using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Knowledge;
using MiaoWu.Core.Text;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Storage;
using MiaoWu.Infrastructure.Tools;

namespace MiaoWu.Infrastructure.Knowledge
{
    /// <summary>
    /// raw 侧车（<c>.state/raw.json</c>）里的一条来源记录。raw 目录本身只放不可变原文，
    /// 标题、标签、来源地址等派生信息全部记在这里。
    /// </summary>
    public sealed class KnowledgeRawEntry
    {
        public KnowledgeRawEntry()
        {
            Tags = new List<string>();
        }

        /// <summary>来源正文的 SHA-256（小写十六进制），用于重复导入判定。</summary>
        public string Sha { get; set; }

        /// <summary>相对知识根、使用反斜杠的路径，例如 <c>raw\2026\12\ab12cd34-paper.md</c>。</summary>
        public string Path { get; set; }

        public string Title { get; set; }

        public List<string> Tags { get; set; }

        /// <summary>原始来源：工作区路径、URL 或 <c>text</c>。</summary>
        public string Source { get; set; }

        public long Bytes { get; set; }

        public DateTimeOffset? IngestedAt { get; set; }

        /// <summary>最近一次编译完成时间；null 表示尚未编译。</summary>
        public DateTimeOffset? CompiledAt { get; set; }
    }

    /// <summary>
    /// raw 侧车索引。读取失败（缺失、损坏）一律退化成空索引，不阻塞工具；
    /// 写入走原子替换。
    /// </summary>
    public sealed class KnowledgeRawIndex
    {
        public const int CurrentVersion = 1;

        public KnowledgeRawIndex()
        {
            Version = CurrentVersion;
            Items = new List<KnowledgeRawEntry>();
        }

        public int Version { get; set; }

        public List<KnowledgeRawEntry> Items { get; set; }

        public KnowledgeRawEntry FindBySha(string sha)
        {
            if (string.IsNullOrWhiteSpace(sha))
            {
                return null;
            }

            foreach (KnowledgeRawEntry item in Items)
            {
                if (item != null && string.Equals(item.Sha, sha.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }

            return null;
        }

        public KnowledgeRawEntry FindByPath(string relativePath)
        {
            string normalized = KnowledgeStore.NormalizeRelative(relativePath);
            if (normalized.Length == 0)
            {
                return null;
            }

            foreach (KnowledgeRawEntry item in Items)
            {
                if (item != null
                    && string.Equals(KnowledgeStore.NormalizeRelative(item.Path), normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }

            return null;
        }

        /// <summary>按 sha 或路径插入 / 覆盖一条记录。</summary>
        public void Upsert(KnowledgeRawEntry entry)
        {
            if (entry == null)
            {
                return;
            }

            for (int i = 0; i < Items.Count; i++)
            {
                KnowledgeRawEntry item = Items[i];
                if (item == null)
                {
                    continue;
                }

                bool sameSha = !string.IsNullOrWhiteSpace(entry.Sha)
                    && string.Equals(item.Sha, entry.Sha, StringComparison.OrdinalIgnoreCase);
                bool samePath = string.Equals(
                    KnowledgeStore.NormalizeRelative(item.Path),
                    KnowledgeStore.NormalizeRelative(entry.Path),
                    StringComparison.OrdinalIgnoreCase);
                if (sameSha || samePath)
                {
                    Items[i] = entry;
                    return;
                }
            }

            Items.Add(entry);
        }
    }

    /// <summary>
    /// 知识库文件层：目录布局、页面读写、派生索引落盘、raw 侧车、体检忽略项、备份与回收站。
    /// 它不调模型、不做参数校验；所有路径都先经知识根的 <see cref="WorkspacePathSandbox"/>。
    /// </summary>
    public sealed class KnowledgeStore
    {
        /// <summary>单个页面文件的字节上限（docs/01 §15）。</summary>
        public const int MaxPageBytes = 64 * 1024;

        private static readonly string[] WikiFolders =
        {
            "sources", "entities", "concepts", "comparisons", "syntheses", "queries", "templates"
        };

        private readonly object _gate = new object();
        private readonly WorkspacePathSandbox _sandbox;
        private readonly Action<string, string> _log;

        private bool _layoutReady;
        private string _layoutError;

        public KnowledgeStore(string root, string backupsDirectory, Action<string, string> log)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                throw new ArgumentException("知识根不能为空。", nameof(root));
            }

            RootPath = Path.GetFullPath(root).TrimEnd('\\', '/');
            BackupsRoot = string.IsNullOrWhiteSpace(backupsDirectory)
                ? null
                : Path.Combine(Path.GetFullPath(backupsDirectory), "knowledge");
            _log = log;
            _sandbox = new WorkspacePathSandbox(RootPath, FileSystemPathProbe.Instance);
        }

        /// <summary>规范化后的知识根（不带末尾分隔符）。</summary>
        public string RootPath { get; }

        public string WikiPath
        {
            get { return Path.Combine(RootPath, "wiki"); }
        }

        public string RawPath
        {
            get { return Path.Combine(RootPath, "raw"); }
        }

        public string StatePath
        {
            get { return Path.Combine(RootPath, ".state"); }
        }

        public string TrashPath
        {
            get { return Path.Combine(RootPath, ".trash"); }
        }

        /// <summary>全局备份目录下的 knowledge 子目录；未配置备份目录时为 null。</summary>
        public string BackupsRoot { get; }

        /// <summary>知识库标识文件。</summary>
        public string LibraryFile
        {
            get { return Path.Combine(RootPath, "knowledge.json"); }
        }

        public string LastError
        {
            get { return _layoutError; }
        }

        /// <summary>把任意相对 / 绝对路径解析到知识根内；失败返回带原因的沙箱结果。</summary>
        public PathSandboxResult Resolve(string relativeOrAbsolute, PathAccessKind kind, bool allowMissing)
        {
            return _sandbox.Resolve(relativeOrAbsolute, kind, allowMissing);
        }

        /// <summary>绝对路径 → 相对知识根（反斜杠）；不在根内返回 null。</summary>
        public string ToRelative(string absolutePath)
        {
            return _sandbox.ToRelativePath(absolutePath);
        }

        /// <summary>
        /// 建立目录布局并做一次可写探测。失败返回 false，原因写进 <see cref="LastError"/>；
        /// 成功后同一实例不再重复探测。
        /// </summary>
        public bool EnsureLayout()
        {
            lock (_gate)
            {
                if (_layoutReady)
                {
                    return true;
                }

                try
                {
                    Directory.CreateDirectory(RootPath);
                    Directory.CreateDirectory(WikiPath);
                    for (int i = 0; i < WikiFolders.Length; i++)
                    {
                        Directory.CreateDirectory(Path.Combine(WikiPath, WikiFolders[i]));
                    }

                    Directory.CreateDirectory(RawPath);
                    Directory.CreateDirectory(Path.Combine(StatePath, "jobs"));
                    Directory.CreateDirectory(Path.Combine(StatePath, "lint"));
                    Directory.CreateDirectory(TrashPath);

                    if (!File.Exists(LibraryFile))
                    {
                        var library = JsonValue.NewObject();
                        library["schemaVersion"] = JsonValue.From(1);
                        library["createdAt"] = JsonValue.From(Format(DateTimeOffset.Now));
                        AtomicFile.WriteAllText(LibraryFile, JsonWriter.WriteIndented(library) + "\n");
                    }

                    EnsureTextFile("wiki\\index.md", "# 知识索引\n\n> 由编译器维护；请勿手工编辑本文件。\n");
                    EnsureTextFile("wiki\\log.md", "# 知识日志\n");
                    EnsureOverviewPage();

                    ProbeWritable();

                    _layoutReady = true;
                    _layoutError = null;
                    return true;
                }
                catch (Exception exception)
                {
                    _layoutError = exception.Message;
                    Log("初始化失败：" + exception.Message);
                    return false;
                }
            }
        }

        /// <summary>确保概览页存在（<c>kn_overview_overview</c>），并补齐必备段落。</summary>
        public void EnsureOverviewPage()
        {
            const string Relative = "wiki\\overview.md";
            PathSandboxResult resolved = Resolve(Relative, PathAccessKind.File, true);
            if (!resolved.IsAllowed)
            {
                throw new KnowledgeException("knowledge_invalid_path", resolved.Detail);
            }

            DateTimeOffset now = DateTimeOffset.Now;
            if (!File.Exists(resolved.NormalizedPath))
            {
                var page = new KnowledgePage
                {
                    Id = "kn_overview_overview",
                    Type = KnowledgePageType.Overview,
                    Title = "知识概览",
                    Summary = "知识库的顶层入口：概览、主题地图与最近变化。",
                    Status = KnowledgePageStatus.Stable,
                    Created = now,
                    Updated = now
                };
                page.Body =
                    "## 概览\n这是一个跨会话、跨工作区的长期事实库。页面由编译器维护，"
                    + "你手写的「笔记 / 我的看法 / 待办」段落不会被覆盖。\n\n"
                    + "## 主题地图\n- 还没有主题，先导入一份来源并编译。\n\n"
                    + "## 最近变化\n- 暂无记录。\n";
                AtomicFile.WriteAllText(resolved.NormalizedPath, KnowledgeFrontMatter.Compose(page));
                return;
            }

            KnowledgePage existing = LoadPage(Relative);
            if (existing == null)
            {
                return;
            }

            string body = existing.Body ?? string.Empty;
            var missing = new StringBuilder();
            if (!KnowledgeMarkdown.ContainsSection(body, "概览"))
            {
                missing.Append("\n\n## 概览\n这是一个跨会话、跨工作区的长期事实库。");
            }

            if (!KnowledgeMarkdown.ContainsSection(body, "主题地图"))
            {
                missing.Append("\n\n## 主题地图\n- 还没有主题。");
            }

            if (!KnowledgeMarkdown.ContainsSection(body, "最近变化"))
            {
                missing.Append("\n\n## 最近变化\n- 暂无记录。");
            }

            if (missing.Length == 0)
            {
                return;
            }

            existing.Body = (body.TrimEnd() + missing + "\n").TrimStart('\n');
            existing.Updated = now;
            WritePage(existing, false);
        }

        /// <summary>读取一页；路径越界抛 <see cref="KnowledgeException"/>，文件不存在返回 null。</summary>
        public KnowledgePage LoadPage(string relativePath)
        {
            PathSandboxResult resolved = Resolve(relativePath, PathAccessKind.File, false);
            if (!resolved.IsAllowed)
            {
                if (resolved.Status == PathSandboxStatus.NotFound)
                {
                    return null;
                }

                throw new KnowledgeException("knowledge_invalid_path", resolved.Detail);
            }

            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(resolved.NormalizedPath);
            }
            catch (Exception exception) when (
                exception is IOException || exception is UnauthorizedAccessException)
            {
                throw new KnowledgeException("knowledge_io_error", "读取页面失败：" + exception.Message);
            }

            Utf8TextInfo info = Utf8Text.Read(bytes);
            string text = info.IsValid ? info.Text : TextEncodings.Utf8.GetString(bytes);
            KnowledgeFrontMatter frontMatter = KnowledgeFrontMatter.Parse(text);
            return frontMatter.ToPage(
                NormalizeRelative(relativePath),
                resolved.NormalizedPath,
                ToolHashing.Sha256Hex(bytes),
                bytes.Length);
        }

        /// <summary>
        /// 扫描 <c>wiki</c> 下全部知识页。索引、日志与语义体检报告（<c>lint-*.md</c>）不是页面，
        /// 一律跳过；坏页不抛出，返回带 <see cref="KnowledgePage.FrontMatterError"/> 的对象。
        /// </summary>
        public List<KnowledgePage> ScanPages()
        {
            var pages = new List<KnowledgePage>();
            if (!Directory.Exists(WikiPath))
            {
                return pages;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(WikiPath, "*.md", SearchOption.AllDirectories);
            }
            catch (Exception exception) when (
                exception is IOException || exception is UnauthorizedAccessException)
            {
                Log("扫描页面失败：" + exception.Message);
                return pages;
            }

            foreach (string file in files)
            {
                string relative = ToRelative(file);
                if (string.IsNullOrEmpty(relative) || IsReservedWikiFile(relative))
                {
                    continue;
                }

                try
                {
                    KnowledgePage page = LoadPage(relative);
                    if (page != null)
                    {
                        pages.Add(page);
                    }
                }
                catch (KnowledgeException exception)
                {
                    Log("跳过无法读取的页面 " + relative + "：" + exception.Message);
                }
            }

            return pages;
        }

        /// <summary>索引、日志与体检报告不进页面列表。</summary>
        public static bool IsReservedWikiFile(string relativePath)
        {
            string normalized = NormalizeRelative(relativePath);
            if (normalized.Length == 0)
            {
                return false;
            }

            string name = normalized;
            int slash = name.LastIndexOf('\\');
            if (slash >= 0)
            {
                name = name.Substring(slash + 1);
            }

            if (name.StartsWith(".", StringComparison.Ordinal))
            {
                return true;
            }

            if (string.Equals(normalized, "wiki\\index.md", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "wiki\\log.md", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // 只把 wiki 根下的 lint-*.md 当报告；子目录里同名文件仍可能是普通页面。
            bool atWikiRoot = string.Equals(
                GetDirectory(normalized),
                "wiki",
                StringComparison.OrdinalIgnoreCase);
            return atWikiRoot
                && name.StartsWith("lint-", StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>读取文本；不存在或不可读返回空串（不抛异常）。</summary>
        public string ReadTextOrEmpty(string relativePath)
        {
            try
            {
                PathSandboxResult resolved = Resolve(relativePath, PathAccessKind.File, false);
                if (!resolved.IsAllowed)
                {
                    return string.Empty;
                }

                byte[] bytes = File.ReadAllBytes(resolved.NormalizedPath);
                Utf8TextInfo info = Utf8Text.Read(bytes);
                return info.IsValid ? info.Text : TextEncodings.Utf8.GetString(bytes);
            }
            catch (Exception exception) when (
                exception is IOException
                || exception is UnauthorizedAccessException
                || exception is KnowledgeException)
            {
                return string.Empty;
            }
        }

        /// <summary>原子写文本；<paramref name="backup"/> 为 true 时先备份旧版。</summary>
        public void WriteText(string relativePath, string text, bool backup)
        {
            PathSandboxResult resolved = Resolve(relativePath, PathAccessKind.File, true);
            if (!resolved.IsAllowed)
            {
                throw new KnowledgeException("knowledge_invalid_path", resolved.Detail);
            }

            if (backup)
            {
                BackupFile(relativePath, null);
            }

            try
            {
                AtomicFile.WriteAllText(resolved.NormalizedPath, text);
            }
            catch (Exception exception) when (
                exception is IOException || exception is UnauthorizedAccessException)
            {
                throw new KnowledgeException("knowledge_io_error", "写入失败：" + exception.Message);
            }
        }

        /// <summary>写一页（frontmatter + 正文）。</summary>
        public void WritePage(KnowledgePage page, bool backup)
        {
            if (page == null)
            {
                throw new ArgumentNullException(nameof(page));
            }

            if (string.IsNullOrWhiteSpace(page.RelativePath))
            {
                throw new KnowledgeException("knowledge_invalid_path", "页面缺少相对路径。");
            }

            string text = KnowledgeFrontMatter.Compose(page);
            int bytes = Encoding.UTF8.GetByteCount(text);
            if (bytes > MaxPageBytes)
            {
                throw new KnowledgeException(
                    "knowledge_page_too_large",
                    "页面超过 " + (MaxPageBytes / 1024) + " KB，请拆分成多页。");
            }

            WriteText(page.RelativePath, text, backup);

            page.SizeBytes = bytes;
            PathSandboxResult resolved = Resolve(page.RelativePath, PathAccessKind.File, false);
            page.AbsolutePath = resolved.IsAllowed ? resolved.NormalizedPath : page.AbsolutePath;
            page.Hash = resolved.IsAllowed ? ToolHashing.Sha256FileHex(resolved.NormalizedPath) : null;
        }

        /// <summary>当前文件哈希（小写十六进制）；不存在返回空串。</summary>
        public string ComputeHash(string relativePath)
        {
            PathSandboxResult resolved = Resolve(relativePath, PathAccessKind.File, false);
            return resolved.IsAllowed ? ToolHashing.Sha256FileHex(resolved.NormalizedPath) : string.Empty;
        }

        /// <summary>
        /// 把旧版复制到 <c>&lt;backups&gt;\knowledge\&lt;yyyyMMdd-HHmmss&gt;\...</c>。
        /// 返回备份绝对路径；文件不存在或未配置备份目录返回 null。
        /// </summary>
        public string BackupFile(string relativePath, string batchStamp)
        {
            if (string.IsNullOrEmpty(BackupsRoot))
            {
                return null;
            }

            PathSandboxResult resolved = Resolve(relativePath, PathAccessKind.File, false);
            if (!resolved.IsAllowed || !File.Exists(resolved.NormalizedPath))
            {
                return null;
            }

            try
            {
                string normalized = NormalizeRelative(relativePath);
                if (normalized.IndexOf("..", StringComparison.Ordinal) >= 0)
                {
                    return null;
                }

                string stamp = string.IsNullOrWhiteSpace(batchStamp)
                    ? DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                    : batchStamp;
                string target = Path.Combine(BackupsRoot, stamp, normalized);
                string directory = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                int suffix = 1;
                string candidate = target;
                while (File.Exists(candidate))
                {
                    candidate = target + "-" + suffix.ToString(CultureInfo.InvariantCulture);
                    suffix++;
                }

                File.Copy(resolved.NormalizedPath, candidate, false);
                return candidate;
            }
            catch (Exception exception) when (
                exception is IOException || exception is UnauthorizedAccessException)
            {
                Log("备份失败 " + relativePath + "：" + exception.Message);
                return null;
            }
        }

        /// <summary>一次写入批次共用的备份目录名。</summary>
        public static string CreateBackupStamp(DateTimeOffset now)
        {
            return now.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 删除只由页面 UI 触发：把文件移进 <c>.trash\&lt;stamp&gt;\</c>。工具不暴露删除。
        /// </summary>
        public bool MoveToTrash(string pageId, out string detail)
        {
            detail = null;
            if (string.IsNullOrWhiteSpace(pageId))
            {
                detail = "页面 id 为空。";
                return false;
            }

            KnowledgePage page = null;
            foreach (KnowledgePage candidate in ScanPages())
            {
                if (string.Equals(candidate.Id, pageId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    page = candidate;
                    break;
                }
            }

            if (page == null || string.IsNullOrWhiteSpace(page.RelativePath))
            {
                detail = "找不到页面：" + pageId;
                return false;
            }

            PathSandboxResult resolved = Resolve(page.RelativePath, PathAccessKind.File, false);
            if (!resolved.IsAllowed)
            {
                detail = resolved.Detail;
                return false;
            }

            try
            {
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                string directory = Path.Combine(TrashPath, stamp);
                Directory.CreateDirectory(directory);
                string target = Path.Combine(directory, Path.GetFileName(resolved.NormalizedPath));
                int suffix = 1;
                while (File.Exists(target))
                {
                    target = Path.Combine(
                        directory,
                        Path.GetFileNameWithoutExtension(resolved.NormalizedPath)
                        + "-" + suffix.ToString(CultureInfo.InvariantCulture)
                        + Path.GetExtension(resolved.NormalizedPath));
                    suffix++;
                }

                File.Move(resolved.NormalizedPath, target);
                detail = "已移到回收站：" + target;
                return true;
            }
            catch (Exception exception) when (
                exception is IOException || exception is UnauthorizedAccessException)
            {
                detail = "移到回收站失败：" + exception.Message;
                return false;
            }
        }

        /// <summary>列出 raw 下的全部文件（相对知识根、反斜杠）。</summary>
        public List<string> EnumerateRawFiles()
        {
            var files = new List<string>();
            if (!Directory.Exists(RawPath))
            {
                return files;
            }

            try
            {
                foreach (string file in Directory.EnumerateFiles(RawPath, "*", SearchOption.AllDirectories))
                {
                    string relative = ToRelative(file);
                    if (!string.IsNullOrEmpty(relative))
                    {
                        files.Add(relative);
                    }
                }
            }
            catch (Exception exception) when (
                exception is IOException || exception is UnauthorizedAccessException)
            {
                Log("枚举 raw 失败：" + exception.Message);
            }

            return files;
        }

        /// <summary>读取 raw 侧车；缺失或损坏返回空索引。</summary>
        public KnowledgeRawIndex LoadRawIndex()
        {
            var index = new KnowledgeRawIndex();
            string text = ReadTextOrEmpty(".state\\raw.json");
            if (string.IsNullOrWhiteSpace(text))
            {
                return index;
            }

            try
            {
                JsonValue root = JsonParser.Parse(text);
                JsonValue items = root.Get("items");
                if (items == null || items.Kind != JsonKind.Array)
                {
                    return index;
                }

                foreach (JsonValue item in items.Items)
                {
                    if (item == null || item.Kind != JsonKind.Object)
                    {
                        continue;
                    }

                    var entry = new KnowledgeRawEntry
                    {
                        Sha = GetString(item, "sha"),
                        Path = NormalizeRelative(GetString(item, "path")),
                        Title = GetString(item, "title"),
                        Source = GetString(item, "source"),
                        Bytes = GetLong(item, "bytes"),
                        IngestedAt = GetTime(item, "ingestedAt"),
                        CompiledAt = GetTime(item, "compiledAt")
                    };

                    JsonValue tags = item.Get("tags");
                    if (tags != null && tags.Kind == JsonKind.Array)
                    {
                        foreach (JsonValue tag in tags.Items)
                        {
                            string value = tag.AsString(null);
                            if (!string.IsNullOrWhiteSpace(value))
                            {
                                entry.Tags.Add(value.Trim());
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(entry.Path))
                    {
                        index.Items.Add(entry);
                    }
                }
            }
            catch (JsonParseException exception)
            {
                Log("raw 侧车损坏，按空索引处理：" + exception.Message);
            }

            return index;
        }

        /// <summary>写 raw 侧车。</summary>
        public void SaveRawIndex(KnowledgeRawIndex index)
        {
            var root = JsonValue.NewObject();
            root["version"] = JsonValue.From(KnowledgeRawIndex.CurrentVersion);
            JsonValue items = JsonValue.NewArray();
            if (index != null)
            {
                foreach (KnowledgeRawEntry entry in index.Items)
                {
                    if (entry == null || string.IsNullOrEmpty(entry.Path))
                    {
                        continue;
                    }

                    var item = JsonValue.NewObject();
                    item["sha"] = JsonValue.From(entry.Sha);
                    item["path"] = JsonValue.From(NormalizeRelative(entry.Path));
                    item["title"] = JsonValue.From(entry.Title);
                    item["source"] = JsonValue.From(entry.Source);
                    item["bytes"] = JsonValue.From((double)entry.Bytes);
                    item["ingestedAt"] = JsonValue.From(Format(entry.IngestedAt));
                    item["compiledAt"] = JsonValue.From(Format(entry.CompiledAt));
                    JsonValue tags = JsonValue.NewArray();
                    if (entry.Tags != null)
                    {
                        foreach (string tag in entry.Tags)
                        {
                            if (!string.IsNullOrWhiteSpace(tag))
                            {
                                tags.Add(JsonValue.From(tag));
                            }
                        }
                    }

                    item["tags"] = tags;
                    items.Add(item);
                }
            }

            root["items"] = items;
            WriteText(".state\\raw.json", JsonWriter.WriteIndented(root) + "\n", false);
        }

        /// <summary>
        /// 读取体检忽略项（<see cref="KnowledgeLintKeys"/> 生成的键：<c>页面id|规则|正文</c>，
        /// 兼容旧的 <c>页面id|KL-xx</c> 与裸 <c>KL-xx</c>）；损坏返回空集合。
        /// </summary>
        public HashSet<string> LoadLintIgnore()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string text = ReadTextOrEmpty(".state\\lint-ignore.json");
            if (string.IsNullOrWhiteSpace(text))
            {
                return set;
            }

            try
            {
                JsonValue root = JsonParser.Parse(text);
                JsonValue items = root.Get("ignore");
                if (items == null || items.Kind != JsonKind.Array)
                {
                    return set;
                }

                foreach (JsonValue item in items.Items)
                {
                    string value = item.AsString(null);
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        set.Add(value.Trim());
                    }
                }
            }
            catch (JsonParseException exception)
            {
                Log("体检忽略项损坏，按空集合处理：" + exception.Message);
            }

            return set;
        }

        /// <summary>写体检忽略项。</summary>
        public void SaveLintIgnore(IEnumerable<string> codes)
        {
            var root = JsonValue.NewObject();
            root["version"] = JsonValue.From(1);
            JsonValue items = JsonValue.NewArray();
            if (codes != null)
            {
                foreach (string code in codes)
                {
                    if (!string.IsNullOrWhiteSpace(code))
                    {
                        items.Add(JsonValue.From(code.Trim()));
                    }
                }
            }

            root["ignore"] = items;
            WriteText(".state\\lint-ignore.json", JsonWriter.WriteIndented(root) + "\n", false);
        }

        /// <summary>读回一次编译任务记录；不存在返回空串。</summary>
        public string ReadJob(string jobId)
        {
            return ReadTextOrEmpty(".state\\jobs\\" + SafeFileName(jobId) + ".json");
        }

        /// <summary>写编译任务记录（断点 / 用量）。</summary>
        public void WriteJob(string jobId, string json)
        {
            WriteText(".state\\jobs\\" + SafeFileName(jobId) + ".json", json ?? string.Empty, false);
        }

        /// <summary>写派生索引 <c>.state/pages.json</c>。</summary>
        public void WritePagesIndex(IReadOnlyList<KnowledgePage> pages)
        {
            var root = JsonValue.NewObject();
            root["version"] = JsonValue.From(1);
            root["generatedAt"] = JsonValue.From(Format(DateTimeOffset.Now));
            JsonValue items = JsonValue.NewArray();
            if (pages != null)
            {
                foreach (KnowledgePage page in pages)
                {
                    if (page == null)
                    {
                        continue;
                    }

                    var item = JsonValue.NewObject();
                    item["id"] = JsonValue.From(page.Id);
                    item["type"] = JsonValue.From(KnowledgePageTypes.ToText(page.Type));
                    item["title"] = JsonValue.From(page.Title);
                    item["summary"] = JsonValue.From(page.Summary);
                    item["status"] = JsonValue.From(KnowledgePageTypes.ToText(page.Status));
                    item["review"] = JsonValue.From(KnowledgePageTypes.ToText(page.Review));
                    item["path"] = JsonValue.From(NormalizeRelative(page.RelativePath));
                    item["hash"] = JsonValue.From(page.Hash);
                    item["size"] = JsonValue.From((double)page.SizeBytes);
                    item["updated"] = JsonValue.From(Format(page.Updated == default(DateTimeOffset) ? (DateTimeOffset?)null : page.Updated));
                    item["tags"] = StringArray(page.Tags);
                    item["aliases"] = StringArray(page.Aliases);
                    items.Add(item);
                }
            }

            root["pages"] = items;
            WriteText(".state\\pages.json", JsonWriter.WriteIndented(root) + "\n", false);
        }

        /// <summary>写派生索引 <c>.state/links.json</c>（正文内链 + related）。</summary>
        public void WriteLinksIndex(IReadOnlyList<KnowledgePage> pages)
        {
            var root = JsonValue.NewObject();
            root["version"] = JsonValue.From(1);
            root["generatedAt"] = JsonValue.From(Format(DateTimeOffset.Now));
            JsonValue items = JsonValue.NewArray();
            if (pages != null)
            {
                foreach (KnowledgePage page in pages)
                {
                    if (page == null || string.IsNullOrWhiteSpace(page.Id))
                    {
                        continue;
                    }

                    foreach (KnowledgeLink link in KnowledgeLinks.Extract(page.Body))
                    {
                        var item = JsonValue.NewObject();
                        item["from"] = JsonValue.From(page.Id);
                        item["to"] = JsonValue.From(link.Id);
                        item["label"] = JsonValue.From(link.Label);
                        item["section"] = JsonValue.From(link.Section);
                        item["kind"] = JsonValue.From("body");
                        items.Add(item);
                    }

                    if (page.Related != null)
                    {
                        foreach (string related in page.Related)
                        {
                            if (string.IsNullOrWhiteSpace(related))
                            {
                                continue;
                            }

                            var item = JsonValue.NewObject();
                            item["from"] = JsonValue.From(page.Id);
                            item["to"] = JsonValue.From(related.Trim());
                            item["label"] = JsonValue.From((string)null);
                            item["section"] = JsonValue.From((string)null);
                            item["kind"] = JsonValue.From("related");
                            items.Add(item);
                        }
                    }
                }
            }

            root["links"] = items;
            WriteText(".state\\links.json", JsonWriter.WriteIndented(root) + "\n", false);
        }

        /// <summary>
        /// 写派生索引 <c>.state/search.json</c>：<c>{"version":1,"docCount":n,"avgLength":x,"terms":{...}}</c>。
        /// 结构对齐 docs/01 §15，供 UI 搜索与体检共用。
        /// </summary>
        public void WriteSearchIndex(IReadOnlyList<KnowledgePage> pages)
        {
            var documents = new List<KnowledgeSearchDocument>();
            if (pages != null)
            {
                foreach (KnowledgePage page in pages)
                {
                    if (page == null || string.IsNullOrWhiteSpace(page.Id))
                    {
                        continue;
                    }

                    documents.Add(new KnowledgeSearchDocument
                    {
                        Id = page.Id,
                        Title = page.Title,
                        Summary = page.Summary,
                        Body = page.Body,
                        Tags = page.Tags,
                        Type = page.Type,
                        Status = page.Status,
                        Updated = page.Updated
                    });
                }
            }

            var terms = new Dictionary<string, Dictionary<int, int>>(StringComparer.Ordinal);
            long totalLength = 0;
            for (int i = 0; i < documents.Count; i++)
            {
                KnowledgeSearchDocument document = documents[i];
                string text = (document.Title ?? string.Empty)
                    + "\n" + (document.Summary ?? string.Empty)
                    + "\n" + string.Join(" ", ToArray(document.Tags))
                    + "\n" + (document.Body ?? string.Empty);
                IReadOnlyList<string> tokens = KnowledgeTokenizer.Tokenize(text);
                totalLength += tokens.Count;
                foreach (string token in tokens)
                {
                    Dictionary<int, int> postings;
                    if (!terms.TryGetValue(token, out postings))
                    {
                        postings = new Dictionary<int, int>();
                        terms[token] = postings;
                    }

                    int count;
                    postings.TryGetValue(i, out count);
                    postings[i] = count + 1;
                }
            }

            var root = JsonValue.NewObject();
            root["version"] = JsonValue.From(1);
            root["docCount"] = JsonValue.From((double)documents.Count);
            root["avgLength"] = JsonValue.From(
                Math.Round(documents.Count == 0 ? 0 : (double)totalLength / documents.Count, 3));

            JsonValue termObject = JsonValue.NewObject();
            foreach (KeyValuePair<string, Dictionary<int, int>> pair in terms)
            {
                JsonValue postings = JsonValue.NewArray();
                foreach (KeyValuePair<int, int> posting in pair.Value)
                {
                    JsonValue entry = JsonValue.NewArray();
                    entry.Add(JsonValue.From((double)posting.Key));
                    entry.Add(JsonValue.From((double)posting.Value));
                    postings.Add(entry);
                }

                termObject[pair.Key] = postings;
            }

            root["terms"] = termObject;
            WriteText(".state\\search.json", JsonWriter.WriteIndented(root) + "\n", false);
        }

        /// <summary>把相对路径规范成反斜杠、去掉前导 <c>.\</c> 与斜杠。</summary>
        public static string NormalizeRelative(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            string text = value.Trim().Replace('/', '\\');
            while (text.StartsWith(".\\", StringComparison.Ordinal))
            {
                text = text.Substring(2);
            }

            return text.TrimStart('\\');
        }

        /// <summary>相对路径的目录部分（不含文件名）；没有目录返回空串。</summary>
        public static string GetDirectory(string relativePath)
        {
            string normalized = NormalizeRelative(relativePath);
            int slash = normalized.LastIndexOf('\\');
            return slash < 0 ? string.Empty : normalized.Substring(0, slash);
        }

        private void ProbeWritable()
        {
            string probe = Path.Combine(StatePath, ".write-probe-" + Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllText(probe, "ok", new UTF8Encoding(false));
            }
            finally
            {
                try
                {
                    if (File.Exists(probe))
                    {
                        File.Delete(probe);
                    }
                }
                catch (IOException)
                {
                }
            }
        }

        private void EnsureTextFile(string relativePath, string content)
        {
            PathSandboxResult resolved = Resolve(relativePath, PathAccessKind.File, true);
            if (!resolved.IsAllowed)
            {
                throw new KnowledgeException("knowledge_invalid_path", resolved.Detail);
            }

            if (!File.Exists(resolved.NormalizedPath))
            {
                AtomicFile.WriteAllText(resolved.NormalizedPath, content);
            }
        }

        private void Log(string message)
        {
            if (_log != null)
            {
                _log("knowledge", message);
            }
        }

        private static string SafeFileName(string value)
        {
            var builder = new StringBuilder();
            foreach (char c in (value ?? string.Empty))
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.')
                {
                    builder.Append(c);
                }

                if (builder.Length >= 80)
                {
                    break;
                }
            }

            return builder.Length == 0 ? KnowledgeSlug.ShortHash(value ?? string.Empty, 8) : builder.ToString();
        }

        private static string Format(DateTimeOffset? value)
        {
            return value.HasValue
                ? value.Value.ToLocalTime().ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)
                : null;
        }

        private static string GetString(JsonValue value, string name)
        {
            JsonValue member = value == null ? null : value.Get(name);
            return member == null ? null : member.AsString(null);
        }

        private static long GetLong(JsonValue value, string name)
        {
            JsonValue member = value == null ? null : value.Get(name);
            return member == null ? 0 : (long)member.AsDouble(0);
        }

        private static DateTimeOffset? GetTime(JsonValue value, string name)
        {
            string text = GetString(value, name);
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            DateTimeOffset parsed;
            return DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out parsed)
                ? parsed
                : (DateTimeOffset?)null;
        }

        private static JsonValue StringArray(IReadOnlyList<string> values)
        {
            JsonValue array = JsonValue.NewArray();
            if (values != null)
            {
                foreach (string value in values)
                {
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        array.Add(JsonValue.From(value));
                    }
                }
            }

            return array;
        }

        private static string[] ToArray(IReadOnlyList<string> values)
        {
            if (values == null || values.Count == 0)
            {
                return new string[0];
            }

            var array = new string[values.Count];
            for (int i = 0; i < values.Count; i++)
            {
                array[i] = values[i] ?? string.Empty;
            }

            return array;
        }
    }
}
