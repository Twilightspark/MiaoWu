using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using MiaoWu.App.Services;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Pets;
using MiaoWu.Core.Settings;
using MiaoWu.Infrastructure.Pets;

namespace MiaoWu.App.Pet
{
    /// <summary>
    /// 桌宠的宿主：把素材、窗口、播放器、状态机与「用户还在不在」的信号接在一起。
    ///
    /// 职责边界：
    /// <list type="bullet">
    /// <item>素材只在启动或开关打开时读一次；没有素材就让桌宠安静地不出现；</item>
    /// <item>状态机（<see cref="PetBehavior"/>）不碰 UI，这里只负责把状态翻译成片段；</item>
    /// <item>位置以窗口左上角（DIP）落在 config.json 的 <c>ui.pet</c> 里，拖完就存。</item>
    /// </list>
    /// 启动失败（缺素材、DPI 异常、窗口创建失败）只写日志，不影响主应用。
    /// </summary>
    public sealed class PetHost : IDisposable
    {
        private readonly AppServices _services;
        private readonly PetInputMonitor _input;
        private readonly DispatcherTimer _stateTimer;
        private readonly DispatcherTimer _throwTimer;
        private readonly Stopwatch _throwClock = new Stopwatch();
        private readonly Func<string> _activeSessionId;
        private readonly Dispatcher _dispatcher;
        private readonly PetPhysicsOptions _physics = PetPhysicsOptions.Default;

        private PetManifest _manifest;
        private PetWindow _window;
        private PetFramePlayer _player;
        private PetBehavior _behavior;
        private PetThrowSimulation _throw;
        private bool _hidden;
        private bool _applied;
        private bool _disposed;

        /// <summary>加载时用到的动作包目录签名；和当前设置不一致就说明该重新加载素材了。</summary>
        private string _loadedPacks = string.Empty;

        /// <summary>正在播的是扩展包里的「待机彩蛋」，播完要回到基础待机。</summary>
        private bool _ambient;

        /// <summary>下一次可以来个待机彩蛋的时间点；只有存在非循环待机片段时才排期。</summary>
        private DateTime _ambientDueUtc = DateTime.MaxValue;

        private readonly Random _random = new Random();

        /// <summary>
        /// <paramref name="activeSessionId"/> 用来把工作状态限定在「当前打开的会话」：
        /// 后台定时任务或别的会话在跑时不要把桌宠切到思考 / 干活。
        /// </summary>
        public PetHost(AppServices services, Func<string> activeSessionId = null)
        {
            if (services == null)
            {
                throw new ArgumentNullException(nameof(services));
            }

            _services = services;
            _activeSessionId = activeSessionId;
            _dispatcher = Dispatcher.CurrentDispatcher;
            _input = new PetInputMonitor();
            _input.Activity += OnUserActivity;

            _stateTimer = new DispatcherTimer(DispatcherPriority.Background);
            _stateTimer.Interval = TimeSpan.FromSeconds(1);
            _stateTimer.Tick += OnStateTick;

            // 抛出后的轨迹用 15ms 的帧回调推进：物理自己按 dt 细分，掉帧也不会穿地。
            _throwTimer = new DispatcherTimer(DispatcherPriority.Render);
            _throwTimer.Interval = TimeSpan.FromMilliseconds(15);
            _throwTimer.Tick += OnThrowTick;

            _services.PetSettingsChanged += OnPetSettingsChanged;
            _services.Activities.Activity += OnAgentActivity;
        }

        /// <summary>右键菜单「打开窗口」：主窗口由 AppHost 负责，这里只把意图转出去。</summary>
        public event EventHandler OpenRequested;

        /// <summary>按当前设置启动、刷新或收起桌宠。设置页改动与启动都走这里。</summary>
        public void Apply()
        {
            if (_disposed)
            {
                return;
            }

            // 任何一次「按设置应用」都重新露出来：右键菜单的隐藏只是本次会话里收起窗口，
            // 用户在托盘或设置 → 宠物里再打开时，走的正是这条路。
            _hidden = false;

            try
            {
                ApplyCore();
            }
            catch (Exception exception)
            {
                _services.Logger.Warn("pet.apply", "桌宠启动失败：" + exception.Message);
                TearDown();
            }
        }

        /// <summary>
        /// 素材是否可用。设置页把开关打开但没有素材时，宿主据此提示一次——
        /// 否则用户只会看到「什么都没发生」。素材随 assets/pet/build 一起发布，
        /// 从源码构建时需要先跑 tools/pet/pet_pipeline.py build。
        /// </summary>
        public bool HasAssets
        {
            get { return _manifest != null; }
        }

        /// <summary>主窗口隐藏/退出时收起桌宠窗口，但保留素材缓存。</summary>
        public void Hide()
        {
            try
            {
                SettleThrow();
                if (_window != null && _window.IsVisible)
                {
                    _window.Hide();
                }

                _input.Stop();
                _stateTimer.Stop();
                _applied = false;
            }
            catch (Exception)
            {
            }
        }

        /// <summary>右键菜单藏的桌宠：只是本次会话里收起窗口，不改 <c>ui.pet.enabled</c>。</summary>
        public bool IsHiddenByMenu
        {
            get { return _hidden; }
        }

        /// <summary>
        /// 右键菜单「隐藏桌宠」：收起窗口并停掉在输入 / 状态机，但保留素材与设置。
        /// 想再看到它，托盘「桌面宠物」或设置 → 宠物里重新应用一次即可（<see cref="Apply"/> 会清掉隐藏态）。
        /// </summary>
        public void HideByMenu()
        {
            if (_disposed || _hidden)
            {
                return;
            }

            _hidden = true;
            try
            {
                SettleThrow();
                if (_window != null)
                {
                    _window.CloseMenu();
                    _window.PetShown = false;
                    _window.RefreshMenu();
                    _window.Hide();
                }

                _input.Stop();
                _stateTimer.Stop();
                _services.Logger.Info("pet.menu", "桌宠已从右键菜单隐藏；可在托盘或设置 → 宠物里重新显示。");
            }
            catch (Exception exception)
            {
                _services.Logger.Warn("pet.menu", "桌宠隐藏失败：" + exception.Message);
            }
        }

        /// <summary>右键菜单「显示桌宠」（菜单本身只会在可见时弹出，这里给状态回滚与验收用）。</summary>
        public void ShowByMenu()
        {
            if (_disposed || !_hidden)
            {
                return;
            }

            _hidden = false;
            try
            {
                if (_window == null || !_applied)
                {
                    // 没有窗口 / 素材时交给 Apply 决定；这里只把标记放开。
                    return;
                }

                _window.PetShown = true;
                _window.RefreshMenu();
                if (!_window.IsVisible)
                {
                    _window.Show();
                }

                _input.Start();
                _stateTimer.Start();
            }
            catch (Exception exception)
            {
                _services.Logger.Warn("pet.menu", "桌宠显示失败：" + exception.Message);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _services.PetSettingsChanged -= OnPetSettingsChanged;
            _services.Activities.Activity -= OnAgentActivity;
            TearDown();
            try
            {
                _input.Dispose();
            }
            catch (Exception)
            {
            }
        }

        private void ApplyCore()
        {
            PetSettings settings = _services.Settings.Ui.Pet
                ?? UiSettingsPolicy.NormalizePet(null);

            if (!settings.Enabled)
            {
                TearDown();
                _applied = false;
                return;
            }

            // 装了 / 删了动作包之后素材集合会变，必须整块重来：窗口、播放器与状态机
            // 都按「这份 manifest 有哪些片段」建过，只换 manifest 会让旧片段留在窗口里。
            if (_manifest == null || !string.Equals(PackSignature(settings), _loadedPacks, StringComparison.Ordinal))
            {
                bool restart = _applied;
                TearDown();
                _applied = false;
                LoadManifest(settings);
                if (_manifest == null)
                {
                    return;
                }

                if (restart)
                {
                    _services.Logger.Info("pet.assets", "动作包变化，桌宠素材已重新加载。");
                }
            }

            EnsureWindow(settings);

            if (!_applied)
            {
                StartBehavior(settings);
                _applied = true;
            }
            else
            {
                _behavior.SleepAfter = GetSleepAfter(settings);
            }

            ApplyPlacement(settings);
            _window.Topmost = settings.Topmost;
            if (!_window.IsVisible)
            {
                _window.Show();
            }

            _window.PetShown = true;
            _window.RefreshMenu();

            _input.Start();
            _stateTimer.Start();
        }

        /// <summary>
        /// 加载基础包，并按设置把已安装且已启用的动作包并进来。
        /// 任何一步失败都只是没有桌宠，不影响主应用。
        /// </summary>
        private void LoadManifest(PetSettings settings)
        {
            IList<string> packs = EnabledPackDirectories(settings);
            var loader = new PetAssetLoader(
                message => _services.Logger.Warn("pet.assets", message));
            _manifest = loader.Load(PetAssetLoader.DefaultDirectory, packs);
            _loadedPacks = string.Join("|", packs);

            if (_manifest == null)
            {
                _loadedPacks = null;
                _services.Logger.Warn(
                    "pet.assets",
                    "没有可用的桌宠素材（" + PetAssetLoader.DefaultDirectory
                    + "），桌宠不会启动。");
                return;
            }

            _services.Logger.Info(
                "pet.assets",
                "桌宠素材已加载：" + _manifest.Clips.Count + " 条片段，画布 "
                + _manifest.CanvasWidth + "×" + _manifest.CanvasHeight
                + "，动作包 " + packs.Count + " 个。");
        }

        /// <summary>已安装且已启用的动作包目录；关掉「扩展动作」时一个都不给。</summary>
        private IList<string> EnabledPackDirectories(PetSettings settings)
        {
            var directories = new List<string>();
            if (settings == null || !settings.PacksEnabled || settings.Packs == null)
            {
                return directories;
            }

            foreach (string id in settings.Packs)
            {
                string directory = _services.PetPacks.InstalledDirectory(id);
                if (!string.IsNullOrEmpty(directory))
                {
                    directories.Add(directory);
                }
            }

            return directories;
        }

        private string PackSignature(PetSettings settings)
        {
            return string.Join("|", EnabledPackDirectories(settings));
        }

        private void EnsureWindow(PetSettings settings)
        {
            if (_window != null)
            {
                return;
            }

            _window = new PetWindow();
            _player = _window.CreatePlayer();

            _window.HitTest = IsOpaqueAt;
            _window.Clicked += OnPetClicked;
            _window.DragStarted += OnPetDragStarted;
            _window.DragFinished += OnPetDragFinished;
            _window.OpenWindowRequested += OnOpenWindowRequested;
            _window.HideToggleRequested += OnHideToggleRequested;
            _player.Completed += OnClipCompleted;

            double scale = PetGeometry.NormalizeScale(settings.Scale);
            _window.ApplyScale(_manifest.CanvasWidth, _manifest.CanvasHeight, scale);
        }

        private void StartBehavior(PetSettings settings)
        {
            _behavior = new PetBehavior(SlotExists, DateTime.UtcNow);
            _behavior.SleepAfter = GetSleepAfter(settings);
            _behavior.StateChanged += OnPetStateChanged;
            _behavior.HopRequested += (sender, args) => SafeHop();

            _ambient = false;
            PlayState(PetState.Idle, true);
            ScheduleAmbient();
        }

        private void ApplyPlacement(PetSettings settings)
        {
            double scale = PetGeometry.NormalizeScale(settings.Scale);
            _window.ApplyScale(_manifest.CanvasWidth, _manifest.CanvasHeight, scale);

            Rect work = SystemParameters.WorkArea;
            double width = _window.Width;
            double height = _window.Height;

            double left;
            double top;
            if (settings.HasPosition)
            {
                left = settings.Left;
                top = settings.Top;
            }
            else
            {
                // 默认站在工作区右下角：脚底离右边缘 48、离底边 16。
                PetGeometry.GetWindowOrigin(
                    _manifest,
                    scale,
                    work.Right - 48,
                    work.Bottom - 16,
                    out left,
                    out top);
            }

            PetGeometry.ClampToWorkArea(
                ref left,
                ref top,
                width,
                height,
                work.Left,
                work.Top,
                work.Right,
                work.Bottom,
                48);

            _window.PlaceAt(left, top);
        }

        private bool SlotExists(string slot)
        {
            return _manifest != null && _manifest.FindBySlot(slot) != null;
        }

        private bool IsOpaqueAt(double normalizedX, double normalizedY)
        {
            PetFrameMask mask = _player == null ? null : _player.CurrentMask;
            if (mask == null)
            {
                return true;
            }

            return mask.Contains(normalizedX, normalizedY);
        }

        private void OnUserActivity(object sender, EventArgs e)
        {
            if (_behavior == null)
            {
                return;
            }

            try
            {
                _behavior.NotifyActivity(DateTime.UtcNow);
            }
            catch (Exception exception)
            {
                _services.Logger.Warn("pet.input", "桌宠输入处理失败：" + exception.Message);
            }
        }

        /// <summary>
        /// 智能体事件 → 桌宠工作档位。只跟随当前会话，事件在发布线程上先过滤再回 UI 线程，
        /// 避免每个 token 的增量事件都把一次 BeginInvoke 压进消息队列。
        /// </summary>
        private void OnAgentActivity(AgentEvent evt)
        {
            if (_disposed || evt == null)
            {
                return;
            }

            PetWorkState? work = MapWorkState(evt);
            if (!work.HasValue)
            {
                return;
            }

            Func<string> provider = _activeSessionId;
            string active = provider == null ? null : provider();
            if (string.IsNullOrEmpty(active)
                || (!string.IsNullOrEmpty(evt.SessionId)
                    && !string.Equals(evt.SessionId, active, StringComparison.Ordinal)))
            {
                return;
            }

            Dispatcher dispatcher = _dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted)
            {
                return;
            }

            if (dispatcher.CheckAccess())
            {
                ApplyWorkState(work.Value);
                return;
            }

            dispatcher.BeginInvoke(new Action(() => ApplyWorkState(work.Value)));
        }

        private static PetWorkState? MapWorkState(AgentEvent evt)
        {
            if (evt is RunStartedEvent || evt is StepStartedEvent)
            {
                return PetWorkState.Thinking;
            }

            if (evt is ToolExecutionStartedEvent || evt is ToolExecutionCompletedEvent)
            {
                return PetWorkState.Working;
            }

            if (evt is RunCompletedEvent)
            {
                return PetWorkState.Done;
            }

            if (evt is RunFailedEvent)
            {
                return PetWorkState.Error;
            }

            if (evt is RunCancelledEvent)
            {
                return PetWorkState.None;
            }

            var paused = evt as SessionPausedChangedEvent;
            if (paused != null && paused.Paused)
            {
                return PetWorkState.None;
            }

            return null;
        }

        private void ApplyWorkState(PetWorkState work)
        {
            if (_disposed || _behavior == null)
            {
                return;
            }

            try
            {
                _behavior.NotifyWork(work, DateTime.UtcNow);
            }
            catch (Exception exception)
            {
                _services.Logger.Warn("pet.work", "桌宠工作状态切换失败：" + exception.Message);
            }
        }

        /// <summary>切换会话时把工作档位清掉，避免上一轮停在「思考」直到下次发消息。</summary>
        public void ResetWork()
        {
            ApplyWorkState(PetWorkState.None);
        }

        private void OnStateTick(object sender, EventArgs e)
        {
            if (_behavior == null)
            {
                return;
            }

            DateTime nowUtc = DateTime.UtcNow;
            try
            {
                _behavior.Tick(nowUtc);
                TickAmbient(nowUtc);
            }
            catch (Exception exception)
            {
                _services.Logger.Warn("pet.tick", "桌宠状态推进失败：" + exception.Message);
            }
        }

        /// <summary>
        /// 待机彩蛋：闲置一会儿就随机播一条扩展包里的非循环待机片段（打哈欠、舔爪），
        /// 播完回基础待机。没有这类片段时永远不排期。
        /// </summary>
        private void TickAmbient(DateTime nowUtc)
        {
            if (_ambient || _player == null || _manifest == null || _behavior == null)
            {
                return;
            }

            if (_behavior.State != PetState.Idle || nowUtc < _ambientDueUtc)
            {
                return;
            }

            PetClip clip = PickAmbientClip();
            if (clip == null)
            {
                _ambientDueUtc = DateTime.MaxValue;
                return;
            }

            _ambient = true;
            _ambientDueUtc = nowUtc + TimeSpan.FromSeconds(45 + _random.Next(60));
            _player.Play(clip, true);
            _player.Resume();
        }

        /// <summary>扩展包里的「一次性待机」片段；基础待机是循环片段，不会被选中。</summary>
        private PetClip PickAmbientClip()
        {
            if (_manifest == null || _manifest.Clips == null)
            {
                return null;
            }

            var candidates = new List<PetClip>(2);
            foreach (PetClip clip in _manifest.Clips)
            {
                if (clip != null && clip.Frames > 0 && !clip.Loop
                    && string.Equals(clip.Slot, PetSlots.Idle, StringComparison.Ordinal))
                {
                    candidates.Add(clip);
                }
            }

            if (candidates.Count == 0)
            {
                return null;
            }

            return candidates[_random.Next(candidates.Count)];
        }

        private void ScheduleAmbient()
        {
            if (PickAmbientClip() == null)
            {
                _ambientDueUtc = DateTime.MaxValue;
                return;
            }

            // 第一次彩蛋不要来得太快：回到待机后先老实呼吸一会儿。
            _ambientDueUtc = DateTime.UtcNow + TimeSpan.FromSeconds(20 + _random.Next(30));
        }

        private void OnPetClicked(object sender, EventArgs e)
        {
            // 飞行中被点一下：先落地停稳，再按「被摸」反应，否则状态会卡在拖拽里。
            SettleThrow();

            if (_behavior == null)
            {
                return;
            }

            _behavior.NotifyClick(DateTime.UtcNow);
        }

        private void OnPetDragStarted(object sender, EventArgs e)
        {
            // 抓住飞在半空的猫：立刻停住轨迹，不让它一边飞一边跟着鼠标。
            StopThrow();
            if (_behavior == null)
            {
                return;
            }

            _behavior.BeginDrag(DateTime.UtcNow);
        }

        /// <summary>
        /// 松手：慢放就原地停下（和以前一样只记位置），甩起来就进入抛掷轨迹，
        /// 撞到工作区边缘反弹、落地压扁，停稳后才写回位置。
        /// </summary>
        private void OnPetDragFinished(object sender, PetDragFinishedEventArgs e)
        {
            if (_behavior == null || _window == null)
            {
                return;
            }

            ClampWindowIntoWorkArea();

            double velocityX = e == null ? 0 : e.VelocityX;
            double velocityY = e == null ? 0 : e.VelocityY;
            double speed = Math.Sqrt(velocityX * velocityX + velocityY * velocityY);
            if (speed >= _physics.ThrowThreshold && TryBeginThrow(velocityX, velocityY))
            {
                return;
            }

            FinishDrag();
        }

        /// <summary>
        /// 按松手速度与窗口当前位置建一条抛掷轨迹。坐标用脚底锚点（<see cref="PetGeometry"/>），
        /// 身体宽度按画布宽度的 1/4 估，撞墙位置才不会比画布边缘差出一大截。
        /// </summary>
        private bool TryBeginThrow(double velocityX, double velocityY)
        {
            if (_manifest == null || _window == null)
            {
                return false;
            }

            PetSettings settings = _services.Settings.Ui.Pet ?? UiSettingsPolicy.NormalizePet(null);
            double scale = PetGeometry.NormalizeScale(settings.Scale);

            double anchorLeft;
            double anchorTop;
            PetGeometry.GetAnchor(_manifest, scale, _window.Left, _window.Top, out anchorLeft, out anchorTop);

            Rect work = SystemParameters.WorkArea;
            double halfWidth = Math.Max(24.0, Math.Min(_manifest.CanvasWidth * scale * 0.25, 140.0));
            double height = Math.Max(24.0, _manifest.AnchorY * scale);

            _throw = new PetThrowSimulation(
                _physics,
                work.Left,
                work.Top,
                work.Right,
                work.Bottom,
                halfWidth,
                height,
                anchorLeft,
                anchorTop,
                velocityX,
                velocityY);

            // 被甩出去时继续播拖拽片段（悬空晃），落地前不要切回待机。
            if (_player != null)
            {
                _player.Resume();
            }

            _throwClock.Restart();
            _throwTimer.Start();
            _services.Logger.Info(
                "pet.throw",
                "桌宠被抛出：速度 " + Math.Round(Math.Sqrt(velocityX * velocityX + velocityY * velocityY))
                + " DIP/s。");
            return true;
        }

        private void OnThrowTick(object sender, EventArgs e)
        {
            PetThrowSimulation flight = _throw;
            if (flight == null || _window == null || _manifest == null)
            {
                StopThrow();
                FinishDrag();
                return;
            }

            double seconds = _throwClock.Elapsed.TotalSeconds;
            _throwClock.Restart();

            PetThrowStep step;
            try
            {
                step = flight.Step(seconds);
            }
            catch (Exception exception)
            {
                _services.Logger.Warn("pet.throw", "桌宠抛掷推进失败：" + exception.Message);
                StopThrow();
                FinishDrag();
                return;
            }

            PlaceAtAnchor(flight.AnchorLeft, flight.AnchorTop);
            if (step.Bounced)
            {
                // 撞左右边缘压横轴，落地 / 撞天花板压纵轴。
                _window.PlaySquash(step.ImpactSpeed, step.Surface == PetImpactSurface.Wall);
            }

            if (flight.IsAtRest)
            {
                StopThrow();
                FinishDrag();
            }
        }

        private void StopThrow()
        {
            try
            {
                _throwTimer.Stop();
            }
            catch (Exception)
            {
            }

            _throwClock.Stop();
            _throw = null;
        }

        /// <summary>飞行中被打断（隐藏、被抓住、被点）：先结算落地位置，再让状态机退出拖拽态。</summary>
        private void SettleThrow()
        {
            if (_throw == null)
            {
                return;
            }

            StopThrow();
            FinishDrag();
        }

        /// <summary>脚底锚点 → 窗口左上角，飞行中每帧都按当前倍率换算一次。</summary>
        private void PlaceAtAnchor(double anchorLeft, double anchorTop)
        {
            if (_window == null || _manifest == null)
            {
                return;
            }

            PetSettings settings = _services.Settings.Ui.Pet ?? UiSettingsPolicy.NormalizePet(null);
            double scale = PetGeometry.NormalizeScale(settings.Scale);

            double left;
            double top;
            PetGeometry.GetWindowOrigin(_manifest, scale, anchorLeft, anchorTop, out left, out top);
            _window.PlaceAt(left, top);
        }

        /// <summary>把窗口夹回工作区，至少留 48 的可抓取范围；返回是否真的移动过。</summary>
        private bool ClampWindowIntoWorkArea()
        {
            if (_window == null)
            {
                return false;
            }

            Rect work = SystemParameters.WorkArea;
            double left = _window.Left;
            double top = _window.Top;
            PetGeometry.ClampToWorkArea(
                ref left,
                ref top,
                _window.Width,
                _window.Height,
                work.Left,
                work.Top,
                work.Right,
                work.Bottom,
                48);

            if (Math.Abs(left - _window.Left) > 0.5 || Math.Abs(top - _window.Top) > 0.5)
            {
                _window.PlaceAt(left, top);
                return true;
            }

            return false;
        }

        /// <summary>拖拽 / 抛掷结束：记住位置并让状态机退出拖拽态。</summary>
        private void FinishDrag()
        {
            if (_behavior == null || _window == null)
            {
                return;
            }

            ClampWindowIntoWorkArea();

            PetSettings pet = _services.Settings.Ui.Pet;
            pet.HasPosition = true;
            pet.Left = _window.Left;
            pet.Top = _window.Top;
            try
            {
                _services.SaveSettings();
            }
            catch (Exception exception)
            {
                _services.Logger.Warn("pet.position", "桌宠位置保存失败：" + exception.Message);
            }

            _behavior.EndDrag(DateTime.UtcNow);
        }

        private void OnOpenWindowRequested(object sender, EventArgs e)
        {
            EventHandler handler = OpenRequested;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }

        private void OnHideToggleRequested(object sender, EventArgs e)
        {
            if (_hidden)
            {
                ShowByMenu();
            }
            else
            {
                HideByMenu();
            }
        }

        private void OnClipCompleted(object sender, EventArgs e)
        {
            if (_behavior == null)
            {
                return;
            }

            if (_ambient)
            {
                // 待机彩蛋播完：回到基础待机循环，不惊动状态机（它还在 Idle）。
                _ambient = false;
                ScheduleAmbient();
                PlayState(PetState.Idle, true);
                return;
            }

            if (_behavior.State == PetState.Sleeping)
            {
                // 入睡片段播完停在末帧；有睡循环片段就接着呼吸，没有就保持不动。
                PetClip loop = _manifest == null ? null : _manifest.FindBySlot(PetSlots.SleepLoop);
                if (loop != null)
                {
                    _player.Play(loop);
                    _player.Resume();
                }

                return;
            }

            _behavior.NotifyClipCompleted(DateTime.UtcNow);
        }

        private void OnPetStateChanged(object sender, PetStateChangedEventArgs e)
        {
            if (e.Current == PetState.Idle)
            {
                ScheduleAmbient();
            }
            else
            {
                _ambient = false;
            }

            PlayState(e.Current, e.Previous == PetState.Dragging && e.Current == PetState.Idle);
        }

        private void PlayState(PetState state, bool restart)
        {
            if (_player == null || _manifest == null)
            {
                return;
            }

            switch (state)
            {
                case PetState.Sleeping:
                    _player.Play(_manifest.FindBySlot(PetSlots.Sleep));
                    return;
                case PetState.Waking:
                    _player.Play(_manifest.FindBySlot(PetSlots.Wake), true);
                    return;
                case PetState.Reacting:
                    _player.Play(PickOrIdle(PetSlots.React), true);
                    return;
                case PetState.Thinking:
                    _player.Play(SlotOrIdle(PetSlots.Think));
                    _player.Resume();
                    return;
                case PetState.Working:
                    _player.Play(PickOrIdle(PetSlots.Work));
                    _player.Resume();
                    return;
                case PetState.Finished:
                    _player.Play(PickOrIdle(PetSlots.Done), true);
                    return;
                case PetState.Failed:
                    _player.Play(PickOrIdle(PetSlots.Error), true);
                    return;
                case PetState.Dragging:
                    PetClip drag = _manifest.FindBySlot(PetSlots.Drag);
                    if (drag != null)
                    {
                        _player.Play(drag, true);
                        _player.Resume();
                    }
                    else
                    {
                        // 没有拖拽片段就停在当前帧，至少不会在窗口跟着鼠标时继续喘气。
                        _player.Pause();
                    }

                    return;
                default:
                    _player.Play(_manifest.FindBySlot(PetSlots.Idle), restart);
                    _player.Resume();
                    return;
            }
        }

        /// <summary>取片段；缺这条就退回待机，避免空播放把上一段留在窗口里。</summary>
        private PetClip SlotOrIdle(string slot)
        {
            PetClip clip = _manifest == null ? null : _manifest.FindBySlot(slot);
            return clip ?? _manifest.FindBySlot(PetSlots.Idle);
        }

        /// <summary>
        /// 同一个槽位有多条（基础片段 + 扩展包变体）时随机挑一条：
        /// 点了十次不该每次都看到同一个反应。缺这条同样退回待机。
        /// </summary>
        private PetClip PickOrIdle(string slot)
        {
            PetClip clip = _manifest == null ? null : _manifest.PickBySlot(slot, _random);
            return clip ?? _manifest.FindBySlot(PetSlots.Idle);
        }

        private void SafeHop()
        {
            try
            {
                if (_window != null)
                {
                    _window.PlayHop();
                }
            }
            catch (Exception)
            {
            }
        }

        private static TimeSpan GetSleepAfter(PetSettings settings)
        {
            int minutes = settings.SleepMinutes;
            if (minutes <= 0)
            {
                // 0 表示不睡：给一个足够大的值，状态机就不会自己转去睡眠。
                return TimeSpan.MaxValue;
            }

            return TimeSpan.FromMinutes(minutes);
        }

        private void OnPetSettingsChanged(object sender, EventArgs e)
        {
            Apply();
        }

        private void TearDown()
        {
            _ambient = false;
            _ambientDueUtc = DateTime.MaxValue;
            _hidden = false;
            StopThrow();
            try
            {
                _input.Stop();
                _stateTimer.Stop();
            }
            catch (Exception)
            {
            }

            if (_behavior != null)
            {
                _behavior.StateChanged -= OnPetStateChanged;
                _behavior = null;
            }

            if (_player != null)
            {
                _player.Completed -= OnClipCompleted;
                _player.Dispose();
                _player = null;
            }

            if (_window != null)
            {
                _window.Clicked -= OnPetClicked;
                _window.DragStarted -= OnPetDragStarted;
                _window.DragFinished -= OnPetDragFinished;
                _window.OpenWindowRequested -= OnOpenWindowRequested;
                _window.HideToggleRequested -= OnHideToggleRequested;
                try
                {
                    _window.Close();
                }
                catch (Exception)
                {
                }

                _window = null;
            }

            _applied = false;
        }
    }
}
