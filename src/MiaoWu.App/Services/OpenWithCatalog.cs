using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using Microsoft.Win32;

namespace MiaoWu.App.Services
{
    /// <summary>打开方式菜单里的一个目标程序。</summary>
    internal sealed class OpenWithApplication
    {
        public OpenWithApplication(
            string id,
            string name,
            string executablePath,
            OpenWithKind kind,
            ImageSource icon)
        {
            Id = id ?? string.Empty;
            Name = name ?? string.Empty;
            ExecutablePath = executablePath ?? string.Empty;
            Kind = kind;
            Icon = icon;
        }

        public string Id { get; }

        public string Name { get; }

        public string ExecutablePath { get; }

        public OpenWithKind Kind { get; }

        public ImageSource Icon { get; }
    }

    internal enum OpenWithKind
    {
        /// <summary>Shell 按文件关联启动的默认程序。</summary>
        Association,

        /// <summary>资源管理器：文件夹直接打开，文件选中定位。</summary>
        Explorer,

        /// <summary>编辑器 / IDE：把路径作为第一个参数。</summary>
        Editor,

        /// <summary>终端：在目标文件夹（文件则取所在目录）打开。</summary>
        Terminal
    }

    /// <summary>一个文件或文件夹可用的打开方式。</summary>
    internal sealed class OpenWithTarget
    {
        public OpenWithTarget(
            string path,
            bool isDirectory,
            IReadOnlyList<OpenWithApplication> applications,
            OpenWithApplication defaultApplication,
            bool defaultIsReveal)
        {
            Path = path ?? string.Empty;
            IsDirectory = isDirectory;
            Applications = applications ?? new OpenWithApplication[0];
            DefaultApplication = defaultApplication;
            DefaultIsReveal = defaultIsReveal;
        }

        public string Path { get; }

        public bool IsDirectory { get; }

        public IReadOnlyList<OpenWithApplication> Applications { get; }

        /// <summary>主按钮的动作；为空且 <see cref="DefaultIsReveal"/> 为真时执行定位。</summary>
        public OpenWithApplication DefaultApplication { get; }

        /// <summary>文件没有任何关联程序时，主按钮退化为“显示文件位置”。</summary>
        public bool DefaultIsReveal { get; }
    }

    /// <summary>
    /// 打开方式目录：发现本机可用的资源管理器 / 编辑器 / 终端，并读取文件关联的默认程序。
    /// 结果按目录或扩展名缓存；图标走 Shell，取不到时界面退回内置几何。
    /// </summary>
    internal static class OpenWithCatalog
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<string, OpenWithApplication> Associations =
            new Dictionary<string, OpenWithApplication>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> MissingAssociations =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static IReadOnlyList<OpenWithApplication> _directoryApplications;

        public static OpenWithTarget Resolve(string path, bool isDirectory)
        {
            string fullPath = NormalizePath(path);
            if (string.IsNullOrEmpty(fullPath))
            {
                return new OpenWithTarget(string.Empty, isDirectory, null, null, false);
            }

            if (isDirectory)
            {
                IReadOnlyList<OpenWithApplication> applications = GetDirectoryApplications();
                OpenWithApplication explorer = applications.FirstOrDefault(app => app.Kind == OpenWithKind.Explorer);
                return new OpenWithTarget(fullPath, true, applications, explorer, false);
            }

            var list = new List<OpenWithApplication>();
            OpenWithApplication association = ResolveAssociation(fullPath);
            if (association != null)
            {
                list.Add(association);
            }

            foreach (OpenWithApplication editor in GetDirectoryApplications().Where(app => app.Kind == OpenWithKind.Editor))
            {
                if (!list.Any(existing => SameExecutable(existing.ExecutablePath, editor.ExecutablePath)))
                {
                    list.Add(editor);
                }
            }

            OpenWithApplication primary = list.Count == 0 ? null : list[0];
            return new OpenWithTarget(fullPath, false, list, primary, primary == null);
        }

        /// <summary>按目标程序启动。找不到路径或启动失败时返回 false。</summary>
        public static bool Open(OpenWithTarget target, OpenWithApplication application)
        {
            if (target == null || application == null)
            {
                return false;
            }

            try
            {
                switch (application.Kind)
                {
                    case OpenWithKind.Explorer:
                        return RevealOrOpen(target.Path, target.IsDirectory);
                    case OpenWithKind.Editor:
                        return Launch(application.ExecutablePath, Quote(target.Path));
                    case OpenWithKind.Terminal:
                        return LaunchTerminal(application.ExecutablePath, target);
                    default:
                        return LaunchShell(target.Path);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>用系统默认关联打开文件；没有关联时退回资源管理器定位。</summary>
        public static bool OpenDefault(OpenWithTarget target)
        {
            if (target == null)
            {
                return false;
            }

            if (target.DefaultIsReveal)
            {
                return RevealOrOpen(target.Path, target.IsDirectory);
            }

            if (target.DefaultApplication == null)
            {
                return RevealOrOpen(target.Path, target.IsDirectory);
            }

            return Open(target, target.DefaultApplication);
        }

        /// <summary>在资源管理器中选中文件；目录则直接打开。</summary>
        public static bool Reveal(string path, bool isDirectory)
        {
            try
            {
                return RevealOrOpen(path, isDirectory);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool RevealOrOpen(string path, bool isDirectory)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            string explorer = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "explorer.exe");
            if (isDirectory)
            {
                return Launch(explorer, Quote(path));
            }

            return Launch(explorer, "/select," + Quote(path));
        }

        private static bool LaunchTerminal(string executablePath, OpenWithTarget target)
        {
            string directory = target.IsDirectory
                ? target.Path
                : Path.GetDirectoryName(target.Path);
            if (string.IsNullOrEmpty(directory))
            {
                directory = target.Path;
            }

            if (string.Equals(Path.GetFileName(executablePath), "wt.exe", StringComparison.OrdinalIgnoreCase)
                || executablePath.IndexOf("WindowsTerminal", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return Launch(executablePath, "-d " + Quote(directory));
            }

            string escaped = directory.Replace("'", "''");
            string command = "Set-Location -LiteralPath '" + escaped + "'";
            return Launch(executablePath, "-NoExit -Command " + Quote(command));
        }

        private static bool LaunchShell(string path)
        {
            var startInfo = new ProcessStartInfo(path)
            {
                UseShellExecute = true
            };
            Process.Start(startInfo);
            return true;
        }

        private static bool Launch(string executablePath, string arguments)
        {
            if (string.IsNullOrEmpty(executablePath))
            {
                return false;
            }

            var startInfo = new ProcessStartInfo(executablePath)
            {
                UseShellExecute = true,
                Arguments = arguments ?? string.Empty
            };
            Process.Start(startInfo);
            return true;
        }

        private static IReadOnlyList<OpenWithApplication> GetDirectoryApplications()
        {
            lock (Sync)
            {
                if (_directoryApplications != null)
                {
                    return _directoryApplications;
                }

                var list = new List<OpenWithApplication>();

                string explorer = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "explorer.exe");
                if (File.Exists(explorer))
                {
                    list.Add(new OpenWithApplication(
                        "explorer",
                        "文件资源管理器",
                        explorer,
                        OpenWithKind.Explorer,
                        FileAppIcon.LoadExecutable(explorer)));
                }

                string code = FindVsCode();
                if (!string.IsNullOrEmpty(code))
                {
                    list.Add(new OpenWithApplication(
                        "vscode",
                        "VS Code",
                        code,
                        OpenWithKind.Editor,
                        FileAppIcon.LoadExecutable(code)));
                }

                string pycharm = FindPyCharm();
                if (!string.IsNullOrEmpty(pycharm))
                {
                    list.Add(new OpenWithApplication(
                        "pycharm",
                        "PyCharm",
                        pycharm,
                        OpenWithKind.Editor,
                        FileAppIcon.LoadExecutable(pycharm)));
                }

                string terminal = FindTerminal(out string terminalName);
                if (!string.IsNullOrEmpty(terminal))
                {
                    list.Add(new OpenWithApplication(
                        "terminal",
                        terminalName,
                        terminal,
                        OpenWithKind.Terminal,
                        FileAppIcon.LoadExecutable(terminal)));
                }

                _directoryApplications = list;
                return _directoryApplications;
            }
        }

        private static OpenWithApplication ResolveAssociation(string path)
        {
            string extension = Path.GetExtension(path);
            if (string.IsNullOrEmpty(extension))
            {
                return null;
            }

            lock (Sync)
            {
                if (Associations.TryGetValue(extension, out OpenWithApplication cached))
                {
                    return cached;
                }

                if (MissingAssociations.Contains(extension))
                {
                    return null;
                }

                string executable = AssocQuery(extension, AssocStr.Executable);
                if (string.IsNullOrWhiteSpace(executable))
                {
                    MissingAssociations.Add(extension);
                    return null;
                }

                executable = Environment.ExpandEnvironmentVariables(executable.Trim());
                string friendly = AssocQuery(extension, AssocStr.FriendlyAppName);
                string name = FirstNonEmpty(
                    friendly,
                    GetFileDescription(executable),
                    Path.GetFileNameWithoutExtension(executable));
                var application = new OpenWithApplication(
                    "assoc:" + executable.ToLowerInvariant(),
                    name,
                    executable,
                    OpenWithKind.Association,
                    FileAppIcon.LoadExecutable(executable));
                Associations[extension] = application;
                return application;
            }
        }

        private static string AssocQuery(string extension, AssocStr query)
        {
            try
            {
                uint length = 1024;
                var buffer = new StringBuilder((int)length);
                int result = AssocQueryStringW(
                    AssocFlags.None,
                    query,
                    extension,
                    "open",
                    buffer,
                    ref length);
                if (result != 0)
                {
                    return null;
                }

                return buffer.ToString();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string FindVsCode()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            string path = FirstExisting(
                Path.Combine(local, @"Programs\Microsoft VS Code\Code.exe"),
                Path.Combine(programFiles, @"Microsoft VS Code\Code.exe"),
                Path.Combine(programFilesX86, @"Microsoft VS Code\Code.exe"),
                FindInAppPaths("Code.exe"));
            return path;
        }

        private static string FindPyCharm()
        {
            string appPath = FirstExisting(
                FindInAppPaths("pycharm64.exe"),
                FindInAppPaths("pycharm.exe"));
            if (!string.IsNullOrEmpty(appPath))
            {
                return appPath;
            }

            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string candidate = FindUnder(
                Path.Combine(local, "Programs"),
                "PyCharm*",
                new[] { @"bin\pycharm64.exe", @"bin\pycharm.exe" },
                2);
            return FirstNonEmpty(
                candidate,
                FindUnder(
                    Path.Combine(local, @"JetBrains\Toolbox\apps"),
                    "PyCharm*",
                    new[] { @"bin\pycharm64.exe", @"bin\pycharm.exe" },
                    5),
                FindUnder(
                    Path.Combine(programFiles, "JetBrains"),
                    "PyCharm*",
                    new[] { @"bin\pycharm64.exe", @"bin\pycharm.exe" },
                    3));
        }

        private static string FindTerminal(out string name)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string alias = Path.Combine(local, @"Microsoft\WindowsApps\wt.exe");
            if (File.Exists(alias))
            {
                name = "Windows Terminal";
                return alias;
            }

            string windowsApps = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "WindowsApps");
            string packaged = FindUnder(
                windowsApps,
                "Microsoft.WindowsTerminal_*",
                new[] { "WindowsTerminal.exe", "wt.exe" },
                2);
            if (!string.IsNullOrEmpty(packaged))
            {
                name = "Windows Terminal";
                return packaged;
            }

            string powershell = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                @"System32\WindowsPowerShell\v1.0\powershell.exe");
            if (File.Exists(powershell))
            {
                name = "PowerShell";
                return powershell;
            }

            name = "命令提示符";
            string cmd = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                @"System32\cmd.exe");
            return File.Exists(cmd) ? cmd : null;
        }

        private static string FindInAppPaths(string executableName)
        {
            foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                {
                    try
                    {
                        using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view))
                        using (RegistryKey key = baseKey.OpenSubKey(
                            @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + executableName))
                        {
                            string value = key == null ? null : key.GetValue(null) as string;
                            if (!string.IsNullOrWhiteSpace(value))
                            {
                                string expanded = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
                                if (File.Exists(expanded))
                                {
                                    return expanded;
                                }
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // 32 / 64 位视图或权限不可用时跳过这一项。
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// 在目录下按通配符找子目录，再检查相对路径；Toolbox 的目录层级比普通安装深，
        /// 用有上限的 BFS，避免扫整个用户目录。
        /// </summary>
        private static string FindUnder(string root, string pattern, string[] relativePaths, int maxDepth)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                return null;
            }

            var pending = new Queue<KeyValuePair<string, int>>();
            pending.Enqueue(new KeyValuePair<string, int>(root, 0));
            while (pending.Count > 0)
            {
                KeyValuePair<string, int> current = pending.Dequeue();
                string[] children;
                try
                {
                    children = Directory.GetDirectories(current.Key, pattern);
                }
                catch (Exception)
                {
                    children = new string[0];
                }

                foreach (string child in children)
                {
                    foreach (string relative in relativePaths)
                    {
                        string candidate = Path.Combine(child, relative);
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                }

                if (current.Value >= maxDepth)
                {
                    continue;
                }

                try
                {
                    foreach (string child in Directory.GetDirectories(current.Key))
                    {
                        pending.Enqueue(new KeyValuePair<string, int>(child, current.Value + 1));
                    }
                }
                catch (Exception)
                {
                    // 权限不足的目录直接跳过。
                }
            }

            return null;
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                return Path.GetFullPath(path);
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static string GetFileDescription(string executablePath)
        {
            try
            {
                if (!File.Exists(executablePath))
                {
                    return null;
                }

                FileVersionInfo info = FileVersionInfo.GetVersionInfo(executablePath);
                return FirstNonEmpty(info.FileDescription, info.ProductName);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string FirstExisting(params string[] paths)
        {
            if (paths == null)
            {
                return null;
            }

            foreach (string path in paths)
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    return path;
                }
            }

            return null;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            if (values == null)
            {
                return string.Empty;
            }

            foreach (string value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }

            return string.Empty;
        }

        private static bool SameExecutable(string left, string right)
        {
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
            {
                return false;
            }

            return string.Equals(
                Path.GetFileName(left),
                Path.GetFileName(right),
                StringComparison.OrdinalIgnoreCase);
        }

        private static string Quote(string value)
        {
            return "\"" + (value ?? string.Empty).Replace("\"", "\\\"") + "\"";
        }

        [DllImport("Shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int AssocQueryStringW(
            AssocFlags flags,
            AssocStr str,
            string pszAssoc,
            string pszExtra,
            StringBuilder pszOut,
            ref uint pcchOut);

        [Flags]
        private enum AssocFlags
        {
            None = 0
        }

        private enum AssocStr
        {
            Executable = 2,
            FriendlyAppName = 4
        }
    }
}
