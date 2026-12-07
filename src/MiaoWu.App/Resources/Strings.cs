using System.Resources;

namespace MiaoWu.App.Resources
{
    /// <summary>
    /// 用户可见文案的统一入口。V1 只有中文，后续可在此切换到多语言资源。
    /// </summary>
    public static class Strings
    {
        private static readonly ResourceManager Manager =
            new ResourceManager("MiaoWu.App.Resources.Strings", typeof(Strings).Assembly);

        public static string AppName => Get(nameof(AppName));

        public static string WindowMinimize => Get(nameof(WindowMinimize));

        public static string WindowMaximize => Get(nameof(WindowMaximize));

        public static string WindowClose => Get(nameof(WindowClose));

        public static string ToggleRightPaneCollapse => Get(nameof(ToggleRightPaneCollapse));

        public static string ToggleRightPaneExpand => Get(nameof(ToggleRightPaneExpand));

        public static string Workspace => Get(nameof(Workspace));

        public static string Sessions => Get(nameof(Sessions));

        public static string Files => Get(nameof(Files));

        public static string Pinned => Get(nameof(Pinned));

        public static string Today => Get(nameof(Today));

        public static string Yesterday => Get(nameof(Yesterday));

        public static string Earlier => Get(nameof(Earlier));

        public static string CapabilityMarket => Get(nameof(CapabilityMarket));

        public static string CapabilityMarketHint => Get(nameof(CapabilityMarketHint));

        public static string MarketCloseTooltip => Get(nameof(MarketCloseTooltip));

        public static string MarketSearchHint => Get(nameof(MarketSearchHint));

        public static string MarketImport => Get(nameof(MarketImport));

        public static string MarketTabsAutomation => Get(nameof(MarketTabsAutomation));

        public static string MarketCollapse => Get(nameof(MarketCollapse));

        public static string MarketActions => Get(nameof(MarketActions));

        public static string MarketOpenFolder => Get(nameof(MarketOpenFolder));

        public static string MarketOpenInEditor => Get(nameof(MarketOpenInEditor));

        public static string MarketCopyPath => Get(nameof(MarketCopyPath));

        public static string MarketRefresh => Get(nameof(MarketRefresh));

        public static string MarketOpenSkillsFolder => Get(nameof(MarketOpenSkillsFolder));

        public static string MarketOpenUserFolder => Get(nameof(MarketOpenUserFolder));

        public static string MarketImportFolder => Get(nameof(MarketImportFolder));

        public static string MarketEmptyImport => Get(nameof(MarketEmptyImport));

        public static string Settings => Get(nameof(Settings));

        public static string Refresh => Get(nameof(Refresh));

        public static string Find => Get(nameof(Find));

        public static string AddToConversation => Get(nameof(AddToConversation));

        public static string NewWorkspace => Get(nameof(NewWorkspace));

        public static string NewWorkspaceTooltip => Get(nameof(NewWorkspaceTooltip));

        public static string ScheduledTasks => Get(nameof(ScheduledTasks));

        public static string PersonalKnowledge => Get(nameof(PersonalKnowledge));

        public static string PersonalKnowledgeHint => Get(nameof(PersonalKnowledgeHint));

        public static string KnowledgeSearchHint => Get(nameof(KnowledgeSearchHint));

        public static string KnowledgeImport => Get(nameof(KnowledgeImport));

        public static string KnowledgeOrganize => Get(nameof(KnowledgeOrganize));

        public static string KnowledgeLint => Get(nameof(KnowledgeLint));

        public static string KnowledgeCloseTooltip => Get(nameof(KnowledgeCloseTooltip));

        public static string KnowledgeActions => Get(nameof(KnowledgeActions));

        public static string KnowledgeTemplates => Get(nameof(KnowledgeTemplates));

        public static string KnowledgeImportTitle => Get(nameof(KnowledgeImportTitle));

        public static string KnowledgeSettingsMenu => Get(nameof(KnowledgeSettingsMenu));

        public static string KnowledgeOpenFolder => Get(nameof(KnowledgeOpenFolder));

        public static string KnowledgeChangeRoot => Get(nameof(KnowledgeChangeRoot));

        public static string KnowledgeOpenRoot => Get(nameof(KnowledgeOpenRoot));

        public static string KnowledgeRootLabel => Get(nameof(KnowledgeRootLabel));

        public static string KnowledgeEnabled => Get(nameof(KnowledgeEnabled));

        public static string KnowledgeAutoCompile => Get(nameof(KnowledgeAutoCompile));

        public static string KnowledgeArchiveAnswers => Get(nameof(KnowledgeArchiveAnswers));

        public static string KnowledgeArchive => Get(nameof(KnowledgeArchive));

        public static string KnowledgeFilterAutomation => Get(nameof(KnowledgeFilterAutomation));

        public static string KnowledgeTabsAutomation => Get(nameof(KnowledgeTabsAutomation));

        public static string KnowledgeLintReport => Get(nameof(KnowledgeLintReport));

        public static string KnowledgeSearch => Get(nameof(KnowledgeSearch));

        public static string ScheduledTasksHint => Get(nameof(ScheduledTasksHint));

        public static string SchedulesCloseTooltip => Get(nameof(SchedulesCloseTooltip));

        public static string SchedulesFilterAutomation => Get(nameof(SchedulesFilterAutomation));

        public static string SchedulesTabsAutomation => Get(nameof(SchedulesTabsAutomation));

        public static string SchedulesSearchHint => Get(nameof(SchedulesSearchHint));

        public static string SchedulesNew => Get(nameof(SchedulesNew));

        public static string SchedulesOverwrite => Get(nameof(SchedulesOverwrite));

        public static string SchedulesReload => Get(nameof(SchedulesReload));

        public static string SchedulesNameLabel => Get(nameof(SchedulesNameLabel));

        public static string SchedulesContentLabel => Get(nameof(SchedulesContentLabel));

        public static string SchedulesDiscard => Get(nameof(SchedulesDiscard));

        public static string NewSession => Get(nameof(NewSession));

        public static string CloseTab => Get(nameof(CloseTab));

        public static string LeftPaneAutomation => Get(nameof(LeftPaneAutomation));

        public static string MiddlePaneAutomation => Get(nameof(MiddlePaneAutomation));

        public static string RightPaneAutomation => Get(nameof(RightPaneAutomation));

        public static string TopBarAutomation => Get(nameof(TopBarAutomation));

        public static string RightSplitterAutomation => Get(nameof(RightSplitterAutomation));

        // ===== P2：左栏导航 =====

        public static string AddWorkspaceTooltip => Get(nameof(AddWorkspaceTooltip));

        public static string RemoveWorkspaceConfirmBody => Get(nameof(RemoveWorkspaceConfirmBody));

        public static string Remove => Get(nameof(Remove));

        public static string Cancel => Get(nameof(Cancel));

        public static string SessionsEmptyHint => Get(nameof(SessionsEmptyHint));

        public static string SearchPendingHint => Get(nameof(SearchPendingHint));

        public static string OpenFileDialogTitle => Get(nameof(OpenFileDialogTitle));

        public static string FilesEmptyHint => Get(nameof(FilesEmptyHint));

        public static string SettingsPendingTitle => Get(nameof(SettingsPendingTitle));

        public static string SettingsPendingBody => Get(nameof(SettingsPendingBody));

        public static string OverlayClose => Get(nameof(OverlayClose));

        public static string NewSessionInWorkspaceTooltip => Get(nameof(NewSessionInWorkspaceTooltip));

        public static string WorkspaceActions => Get(nameof(WorkspaceActions));

        public static string SessionActions => Get(nameof(SessionActions));

        public static string FileActions => Get(nameof(FileActions));

        public static string PinWorkspace => Get(nameof(PinWorkspace));

        public static string UnpinWorkspace => Get(nameof(UnpinWorkspace));

        public static string RenameWorkspace => Get(nameof(RenameWorkspace));

        public static string ClearWorkspaceSessions => Get(nameof(ClearWorkspaceSessions));

        public static string RemoveWorkspace => Get(nameof(RemoveWorkspace));

        public static string DeleteWorkspace => Get(nameof(DeleteWorkspace));

        public static string DeleteWorkspaceConfirmTitle => Get(nameof(DeleteWorkspaceConfirmTitle));

        public static string DeleteWorkspaceConfirmBody => Get(nameof(DeleteWorkspaceConfirmBody));

        public static string PinSession => Get(nameof(PinSession));

        public static string UnpinSession => Get(nameof(UnpinSession));

        public static string RenameSessionTitle => Get(nameof(RenameSessionTitle));

        public static string ArchiveSession => Get(nameof(ArchiveSession));

        public static string UnarchiveSession => Get(nameof(UnarchiveSession));

        public static string DeleteSession => Get(nameof(DeleteSession));

        public static string Archived => Get(nameof(Archived));

        public static string RenameFile => Get(nameof(RenameFile));

        public static string DeleteFile => Get(nameof(DeleteFile));

        public static string Delete => Get(nameof(Delete));

        public static string DeleteFileConfirmTitle => Get(nameof(DeleteFileConfirmTitle));

        public static string WorkspaceNameEmptyError => Get(nameof(WorkspaceNameEmptyError));

        public static string SessionTitleEmptyError => Get(nameof(SessionTitleEmptyError));

        // ===== P2：中栏画布 =====

        public static string AddToConversationPendingHint => Get(nameof(AddToConversationPendingHint));

        public static string FindPlaceholder => Get(nameof(FindPlaceholder));

        public static string FindNoMatches => Get(nameof(FindNoMatches));

        public static string FindPrev => Get(nameof(FindPrev));

        public static string FindNext => Get(nameof(FindNext));

        public static string Loading => Get(nameof(Loading));

        public static string Truncated => Get(nameof(Truncated));

        public static string BinaryPreviewTitle => Get(nameof(BinaryPreviewTitle));

        public static string BinaryPreviewBody => Get(nameof(BinaryPreviewBody));

        public static string DocumentErrorTitle => Get(nameof(DocumentErrorTitle));

        public static string Retry => Get(nameof(Retry));

        public static string CopyCode => Get(nameof(CopyCode));

        public static string Copied => Get(nameof(Copied));

        public static string DiffTabTitle => Get(nameof(DiffTabTitle));

        public static string CommandOutputTabTitle => Get(nameof(CommandOutputTabTitle));

        public static string CommandPrompt => Get(nameof(CommandPrompt));

        public static string SessionsListAutomation => Get(nameof(SessionsListAutomation));

        public static string FileTreeAutomation => Get(nameof(FileTreeAutomation));

        public static string TabsAutomation => Get(nameof(TabsAutomation));

        public static string AddTabTooltip => Get(nameof(AddTabTooltip));

        public static string FileMissingError => Get(nameof(FileMissingError));

        // ===== 右栏工作台：空白页入口与三个功能页 =====

        public static string RightPaneEmptyAutomation => Get(nameof(RightPaneEmptyAutomation));

        public static string RightPaneOpenFiles => Get(nameof(RightPaneOpenFiles));

        public static string RightPaneOpenFilesHint => Get(nameof(RightPaneOpenFilesHint));

        public static string RightPaneOpenTerminal => Get(nameof(RightPaneOpenTerminal));

        public static string RightPaneOpenTerminalHint => Get(nameof(RightPaneOpenTerminalHint));

        public static string RightPaneOpenVersions => Get(nameof(RightPaneOpenVersions));

        public static string RightPaneOpenVersionsHint => Get(nameof(RightPaneOpenVersionsHint));

        /// <summary>右栏开始页标题（工作台）。</summary>
        public static string RightPaneStartTitle => Get(nameof(RightPaneStartTitle));

        /// <summary>右栏开始页的一句话说明。</summary>
        public static string RightPaneStartIntro => Get(nameof(RightPaneStartIntro));

        public static string RightPaneNoWorkspace => Get(nameof(RightPaneNoWorkspace));

        public static string FileBrowserTitle => Get(nameof(FileBrowserTitle));

        public static string FileBrowserRefresh => Get(nameof(FileBrowserRefresh));

        public static string FileBrowserEmpty => Get(nameof(FileBrowserEmpty));

        public static string FileBrowserNoWorkspace => Get(nameof(FileBrowserNoWorkspace));

        public static string FileBrowserAutomation => Get(nameof(FileBrowserAutomation));

        public static string TerminalTitle => Get(nameof(TerminalTitle));

        public static string TerminalInputHint => Get(nameof(TerminalInputHint));

        public static string TerminalRun => Get(nameof(TerminalRun));

        public static string TerminalStop => Get(nameof(TerminalStop));

        public static string TerminalClear => Get(nameof(TerminalClear));

        public static string TerminalReady => Get(nameof(TerminalReady));

        public static string TerminalRunning => Get(nameof(TerminalRunning));

        public static string TerminalNoWorkspace => Get(nameof(TerminalNoWorkspace));

        public static string TerminalSandboxedHint => Get(nameof(TerminalSandboxedHint));

        public static string TerminalFullAccessHint => Get(nameof(TerminalFullAccessHint));

        public static string TerminalUnavailable => Get(nameof(TerminalUnavailable));

        public static string TerminalAutomation => Get(nameof(TerminalAutomation));

        public static string VersionsTitle => Get(nameof(VersionsTitle));

        public static string VersionsSaveNow => Get(nameof(VersionsSaveNow));

        public static string VersionsRefresh => Get(nameof(VersionsRefresh));

        public static string VersionsEmptyTitle => Get(nameof(VersionsEmptyTitle));

        public static string VersionsEmptyBody => Get(nameof(VersionsEmptyBody));

        public static string VersionsNoWorkspace => Get(nameof(VersionsNoWorkspace));

        public static string VersionsNoSelection => Get(nameof(VersionsNoSelection));

        public static string VersionsCurrent => Get(nameof(VersionsCurrent));

        public static string VersionsRestore => Get(nameof(VersionsRestore));

        public static string VersionsRestoreTitle => Get(nameof(VersionsRestoreTitle));

        public static string VersionsRestoreConfirm => Get(nameof(VersionsRestoreConfirm));

        public static string VersionsSaved => Get(nameof(VersionsSaved));

        public static string VersionsRestored => Get(nameof(VersionsRestored));

        public static string VersionsLoadFailed => Get(nameof(VersionsLoadFailed));

        public static string VersionsBusy => Get(nameof(VersionsBusy));

        public static string VersionsChangedFiles => Get(nameof(VersionsChangedFiles));

        public static string VersionsAutoPaused => Get(nameof(VersionsAutoPaused));

        public static string VersionsAutoOff => Get(nameof(VersionsAutoOff));

        public static string VersionsAutomation => Get(nameof(VersionsAutomation));

        public static string VersionsUnavailable => Get(nameof(VersionsUnavailable));

        public static string VersionTriggerAuto => Get(nameof(VersionTriggerAuto));

        public static string VersionTriggerManual => Get(nameof(VersionTriggerManual));

        public static string VersionTriggerPreRestore => Get(nameof(VersionTriggerPreRestore));

        public static string VersionTriggerSessionStart => Get(nameof(VersionTriggerSessionStart));

        public static string VersionTriggerStartup => Get(nameof(VersionTriggerStartup));

        public static string VersionTriggerExit => Get(nameof(VersionTriggerExit));

        public static string VersionTriggerEdit => Get(nameof(VersionTriggerEdit));

        public static string VersionTriggerTurnEnd => Get(nameof(VersionTriggerTurnEnd));

        public static string VersionsStatus(string used, string limit, string lastSaved)
        {
            return string.Format(Get("VersionsStatusFormat"), used, limit, lastSaved);
        }

        public static string VersionsRestorePlan(int modified, int restored, int extra)
        {
            return string.Format(Get("VersionsRestorePlanFormat"), modified, restored, extra);
        }

        public static string VersionFileCount(int count)
        {
            return string.Format(Get("VersionFileCountFormat"), count);
        }

        public static string VersionChanges(int added, int modified, int deleted)
        {
            return string.Format(Get("VersionChangesFormat"), added, modified, deleted);
        }

        public static string DocumentScrollAutomation => Get(nameof(DocumentScrollAutomation));

        public static string FindCount(int count)
        {
            return string.Format(Get("FindCountFormat"), count);
        }

        public static string FindPosition(int position, int count)
        {
            return string.Format(Get("FindPositionFormat"), position, count);
        }

        public static string ExitCode(int exitCode)
        {
            return string.Format(Get("ExitCodeFormat"), exitCode);
        }

        public static string Duration(string duration)
        {
            return string.Format(Get("DurationFormat"), duration);
        }

        // ---- 每轮改动卡片（docs/04 §14.9）----

        public static string TurnChangesOpenToolTip => Get(nameof(TurnChangesOpenToolTip));

        public static string TurnChangesFoldToolTip => Get(nameof(TurnChangesFoldToolTip));

        public static string TurnChangesPreviewLoading => Get(nameof(TurnChangesPreviewLoading));

        public static string TurnChangesReveal => Get(nameof(TurnChangesReveal));

        public static string TurnChangesRowToolTip => Get(nameof(TurnChangesRowToolTip));

        public static string VersionsOpenMissing => Get(nameof(VersionsOpenMissing));

        public static string VersionsDiffMissing => Get(nameof(VersionsDiffMissing));

        public static string VersionsDiffUnavailable => Get(nameof(VersionsDiffUnavailable));

        public static string VersionsDiffBinary => Get(nameof(VersionsDiffBinary));

        public static string VersionsDiffOversized => Get(nameof(VersionsDiffOversized));

        public static string VersionsDiffEmpty => Get(nameof(VersionsDiffEmpty));

        public static string VersionsFileDiffHeader => Get(nameof(VersionsFileDiffHeader));

        // ---- 右栏版本页：固定 / 删除 / 分支（versions-ui）----

        public static string VersionsPinnedBadge => Get(nameof(VersionsPinnedBadge));

        public static string VersionsPin => Get(nameof(VersionsPin));

        public static string VersionsUnpin => Get(nameof(VersionsUnpin));

        public static string VersionsPinnedStatus => Get(nameof(VersionsPinnedStatus));

        public static string VersionsUnpinnedStatus => Get(nameof(VersionsUnpinnedStatus));

        public static string VersionsDelete => Get(nameof(VersionsDelete));

        public static string VersionsDeleteTitle => Get(nameof(VersionsDeleteTitle));

        public static string VersionsDeleteMessage => Get(nameof(VersionsDeleteMessage));

        public static string VersionsDeleteConfirm => Get(nameof(VersionsDeleteConfirm));

        public static string VersionsDeleted => Get(nameof(VersionsDeleted));

        public static string VersionsDeletePinned => Get(nameof(VersionsDeletePinned));

        public static string VersionsDeleteCurrent => Get(nameof(VersionsDeleteCurrent));

        public static string VersionsBranchToolTip => Get(nameof(VersionsBranchToolTip));

        public static string VersionsBranchHeader => Get(nameof(VersionsBranchHeader));

        public static string VersionsBranchListAutomation => Get(nameof(VersionsBranchListAutomation));

        public static string VersionsBranchCreate => Get(nameof(VersionsBranchCreate));

        public static string VersionsBranchDelete => Get(nameof(VersionsBranchDelete));

        public static string VersionsBranchDeleteToolTip => Get(nameof(VersionsBranchDeleteToolTip));

        public static string VersionsBranchDeleteBlocked => Get(nameof(VersionsBranchDeleteBlocked));

        public static string VersionsBranchSwitchMessage => Get(nameof(VersionsBranchSwitchMessage));

        public static string VersionsBranchSwitchConfirm => Get(nameof(VersionsBranchSwitchConfirm));

        public static string VersionsBranchDeleteMessage => Get(nameof(VersionsBranchDeleteMessage));

        public static string VersionsBranchDeleteConfirm => Get(nameof(VersionsBranchDeleteConfirm));

        public static string VersionsBranchCreateName => Get(nameof(VersionsBranchCreateName));

        public static string VersionsBranchNameEmpty => Get(nameof(VersionsBranchNameEmpty));

        public static string VersionsBranchNameInvalid => Get(nameof(VersionsBranchNameInvalid));

        public static string VersionsBranchNameDuplicate => Get(nameof(VersionsBranchNameDuplicate));

        public static string VersionsBranchCreateNoHead => Get(nameof(VersionsBranchCreateNoHead));

        public static string VersionsBranchSwitchTitle(string name)
        {
            return string.Format(Get("VersionsBranchSwitchTitleFormat"), name);
        }

        public static string VersionsBranchSwitched(string name)
        {
            return string.Format(Get("VersionsBranchSwitchedFormat"), name);
        }

        public static string VersionsBranchDeleteTitle(string name)
        {
            return string.Format(Get("VersionsBranchDeleteTitleFormat"), name);
        }

        public static string VersionsBranchDeleted(string name)
        {
            return string.Format(Get("VersionsBranchDeletedFormat"), name);
        }

        public static string VersionsBranchCreated(string name)
        {
            return string.Format(Get("VersionsBranchCreatedFormat"), name);
        }

        public static string VersionsBranchNameTooLong(int max)
        {
            return string.Format(Get("VersionsBranchNameTooLongFormat"), max);
        }

        // ---- 设置页「工作区」组（versions-ui）----

        public static string VersionsSettingsGroup => Get(nameof(VersionsSettingsGroup));

        public static string VersionsSettingsEnabled => Get(nameof(VersionsSettingsEnabled));

        public static string VersionsSettingsInterval => Get(nameof(VersionsSettingsInterval));

        public static string VersionsSettingsMaxSnapshots => Get(nameof(VersionsSettingsMaxSnapshots));

        public static string VersionsSettingsMaxBytes => Get(nameof(VersionsSettingsMaxBytes));

        public static string VersionsSettingsMinutes => Get(nameof(VersionsSettingsMinutes));

        public static string VersionsSettingsGb(int gigabytes)
        {
            return string.Format(Get("VersionsSettingsGbFormat"), gigabytes);
        }

        public static string VersionsSettingsInvalidNumber(int min, int max)
        {
            return string.Format(Get("VersionsSettingsInvalidNumberFormat"), min, max);
        }

        public static string VersionsSettingsIntervalClamped(int minutes)
        {
            return string.Format(Get("VersionsSettingsIntervalClampedFormat"), minutes);
        }

        // ---- 设置页「界面材质」行（基础组）----

        public static string SettingsMaterial => Get(nameof(SettingsMaterial));

        public static string SettingsMaterialAuto => Get(nameof(SettingsMaterialAuto));

        public static string SettingsMaterialPaper => Get(nameof(SettingsMaterialPaper));

        public static string SettingsMaterialMist => Get(nameof(SettingsMaterialMist));

        public static string SettingsMaterialGlass => Get(nameof(SettingsMaterialGlass));

        public static string SettingsMaterialAutoTooltip => Get(nameof(SettingsMaterialAutoTooltip));

        public static string SettingsMaterialDowngradedTooltip => Get(nameof(SettingsMaterialDowngradedTooltip));

        public static string SettingsMaterialHighContrastTooltip => Get(nameof(SettingsMaterialHighContrastTooltip));

        private static string Get(string key)
        {
            return Manager.GetString(key) ?? key;
        }
    }
}
