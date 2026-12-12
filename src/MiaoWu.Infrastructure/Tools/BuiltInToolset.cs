using System;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Knowledge;
using MiaoWu.Infrastructure.Settings;

namespace MiaoWu.Infrastructure.Tools
{
    /// <summary>
    /// 内置工具的组合。AppHost 负责创建审计日志与审批服务，这里只装配工具本身，
    /// 避免工具层反向依赖 UI 或运行时。
    /// </summary>
    public static class BuiltInToolset
    {
        public static ToolRegistry CreateRegistry(
            IAppPaths appPaths,
            IClock clock,
            BackgroundJobRegistry jobs = null,
            IUserQuestionService questions = null,
            IWebSearchProvider search = null,
            MiaoWu.Core.Agents.Schedules.IScheduleService schedules = null,
            IKnowledgeService knowledge = null,
            SettingsService settings = null,
            MiaoWu.Core.Versions.ITurnChangeCapture turnChangeCapture = null,
            bool subagentsEnabled = false,
            MiaoWu.Core.ComputerUse.IComputerUseService computerUse = null)
        {
            if (appPaths == null)
            {
                throw new ArgumentNullException(nameof(appPaths));
            }

            clock = clock ?? SystemClock.Instance;
            jobs = jobs ?? new BackgroundJobRegistry();

            var registry = new ToolRegistry();
            registry.Register(new ReadTool());
            registry.Register(new ReadImageTool(appPaths));
            registry.Register(new GlobTool());
            registry.Register(new GrepTool());

            var writer = new WriteTool(
                new FileBackupService(appPaths.BackupsDirectory),
                clock,
                null,
                turnChangeCapture);
            registry.Register(writer);
            registry.Register(new EditTool(writer));
            registry.Register(new PwshTool(jobs));
            registry.Register(new SkillTool(appPaths.UserSkillsDirectory));
            registry.Register(new WorkingDirectoryTool());
            registry.Register(new WebFetchTool(new HttpWebPageFetcher()));
            registry.Register(new WebSearchTool(
                search ?? new DuckDuckGoSearchProvider(new HttpWebPageFetcher())));
            registry.Register(new JobListTool(jobs));
            registry.Register(new JobOutputTool(jobs));
            registry.Register(new JobKillTool(jobs));
            registry.Register(new PresentTool());
            registry.Register(new CreateGoalTool());
            registry.Register(new GetGoalTool());
            registry.Register(new UpdateGoalTool());
            registry.Register(new RequestCompactionTool());

            // 定时任务需要宿主提供投递通道；没有服务时不注册，避免模型调用后必然拿到 schedule_unavailable。
            if (schedules != null)
            {
                registry.Register(new ScheduleCreateTool(schedules));
                registry.Register(new ScheduleEditTool(schedules));
                registry.Register(new ScheduleListTool(schedules));
                registry.Register(new ScheduleViewTool(schedules));
            }

            // 提问通道是宿主能力：没有通道时不注册，避免模型调用后必然拿到 question_unavailable。
            if (questions != null)
            {
                registry.Register(new AskUserQuestionTool(questions));
            }

            // 个人知识：服务缺失时不注册，避免模型拿到一整套必然失败的 knowledge_* 工具。
            if (knowledge != null)
            {
                registry.Register(new KnowledgeSearchTool(knowledge));
                registry.Register(new KnowledgeReadTool(knowledge));
                registry.Register(new KnowledgeListTool(knowledge));
                registry.Register(new KnowledgeIngestTool(knowledge));
                registry.Register(new KnowledgeCompileTool(knowledge));
                registry.Register(new KnowledgeWriteTool(knowledge));
                registry.Register(new KnowledgeLintTool(knowledge));
            }

            // 设置工具：直接把 config.json 的受控读写收在宿主里，不经过命令沙箱。
            if (settings != null)
            {
                registry.Register(new SettingsGetTool(settings));
                registry.Register(new SettingsSetTool(settings));
            }

            // 子智能体：设置里关掉时不注册（模型看不到这几个工具），
            // 已经跑起来的子级不受影响（它们的会话与工具清单已就位）。
            if (subagentsEnabled)
            {
                registry.Register(new SubagentTool());
                registry.Register(new SubagentTool(MiaoWu.Core.Agents.Subagents.SubagentMode.Fork));
                registry.Register(new SendMessageTool());
                registry.Register(new InterruptAgentTool());
                registry.Register(new ListAgentsTool());
            }

            // 电脑操作：工具常驻注册，执行时读设置里的开关；关闭时返回 cu_disabled，
            // 这样 settings_set 打开后不用重启就能用。
            if (computerUse != null)
            {
                registry.Register(new ComputerStateTool(computerUse));
                registry.Register(new ComputerActTool(computerUse));
                registry.Register(new ComputerAppTool(computerUse));
                registry.Register(new ComputerEndTool(computerUse));
            }

            return registry;
        }
    }
}
