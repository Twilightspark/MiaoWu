namespace MiaoWu.Core.Abstractions
{
    /// <summary>
    /// 定义应用在本机的数据目录布局。
    /// 具体路径由基础设施层提供，应用层不直接拼接本地路径。
    /// </summary>
    public interface IAppPaths
    {
        string RootDirectory { get; }

        string DataDirectory { get; }

        string AttachmentsDirectory { get; }

        string BackupsDirectory { get; }

        string LogsDirectory { get; }

        string CacheDirectory { get; }

        string ExportsDirectory { get; }

        /// <summary>config.json：应用设置与 firstLaunch 首启项。</summary>
        string SettingsFilePath { get; }

        string DatabaseFilePath { get; }

        /// <summary>data\providers.json：Provider 与模型目录。</summary>
        string ProvidersFilePath { get; }

        /// <summary>data\secrets.dat：DPAPI 加密的 API Key。</summary>
        string SecretsFilePath { get; }

        /// <summary>用户级技能目录（跨工作区）；技能池激活到用户级时的落地目录。</summary>
        string UserSkillsDirectory { get; }

        /// <summary>
        /// 技能池目录（<c>用户目录\.miaowu\skill-pool</c>）：所有技能文件的母本，
        /// 用户级 / 工作区级激活只复制副本，母本不动。
        /// </summary>
        string SkillPoolDirectory { get; }

        /// <summary>用户全局指令 AGENTS.md。</summary>
        string UserInstructionsFilePath { get; }

        /// <summary>工具溢出正文缓存目录。</summary>
        string ToolOutputCacheDirectory { get; }

        /// <summary>更新安装包缓存目录（<c>cache\updates</c>）。</summary>
        string UpdatesCacheDirectory { get; }

        /// <summary>
        /// 远程动作包的安装目录（<c>pets</c>）。程序目录安装后不可写，
        /// 所以扩展素材只能落在用户目录里。
        /// </summary>
        string PetsDirectory { get; }

        /// <summary>创建缺失的应用目录。重复调用应为幂等操作。</summary>
        void EnsureCreated();
    }
}
