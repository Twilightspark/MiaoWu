using System;
using System.Windows;
using System.Windows.Threading;
using MiaoWu.App.Services;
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

        private PetManifest _manifest;
        private PetWindow _window;
        private PetFramePlayer _player;
        private PetBehavior _behavior;
        private bool _applied;
        private bool _disposed;

        public PetHost(AppServices services)
        {
            if (services == null)
            {
                throw new ArgumentNullException(nameof(services));
            }

            _services = services;
            _input = new PetInputMonitor();
            _input.Activity += OnUserActivity;

            _stateTimer = new DispatcherTimer(DispatcherPriority.Background);
            _stateTimer.Interval = TimeSpan.FromSeconds(1);
            _stateTimer.Tick += OnStateTick;

            _services.PetSettingsChanged += OnPetSettingsChanged;
        }

        /// <summary>按当前设置启动、刷新或收起桌宠。设置页改动与启动都走这里。</summary>
        public void Apply()
        {
            if (_disposed)
            {
                return;
            }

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

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _services.PetSettingsChanged -= OnPetSettingsChanged;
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

            if (_manifest == null)
            {
                var loader = new PetAssetLoader(
                    message => _services.Logger.Warn("pet.assets", message));
                _manifest = loader.Load(PetAssetLoader.DefaultDirectory);
                if (_manifest == null)
                {
                    _services.Logger.Warn(
                        "pet.assets",
                        "没有可用的桌宠素材（" + PetAssetLoader.DefaultDirectory
                        + "），桌宠不会启动。");
                    return;
                }

                _services.Logger.Info(
                    "pet.assets",
                    "桌宠素材已加载：" + _manifest.Clips.Count + " 条片段，画布 "
                    + _manifest.CanvasWidth + "×" + _manifest.CanvasHeight + "。");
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

            _input.Start();
            _stateTimer.Start();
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

            PlayState(PetState.Idle, true);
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

        private void OnStateTick(object sender, EventArgs e)
        {
            if (_behavior == null)
            {
                return;
            }

            try
            {
                _behavior.Tick(DateTime.UtcNow);
            }
            catch (Exception exception)
            {
                _services.Logger.Warn("pet.tick", "桌宠状态推进失败：" + exception.Message);
            }
        }

        private void OnPetClicked(object sender, EventArgs e)
        {
            if (_behavior == null)
            {
                return;
            }

            _behavior.NotifyClick(DateTime.UtcNow);
        }

        private void OnPetDragStarted(object sender, EventArgs e)
        {
            if (_behavior == null)
            {
                return;
            }

            _behavior.BeginDrag(DateTime.UtcNow);
        }

        private void OnPetDragFinished(object sender, EventArgs e)
        {
            if (_behavior == null || _window == null)
            {
                return;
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
            }

            PetSettings pet = _services.Settings.Ui.Pet;
            pet.HasPosition = true;
            pet.Left = left;
            pet.Top = top;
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

        private void OnClipCompleted(object sender, EventArgs e)
        {
            if (_behavior == null)
            {
                return;
            }

            _behavior.NotifyClipCompleted(DateTime.UtcNow);
        }

        private void OnPetStateChanged(object sender, PetStateChangedEventArgs e)
        {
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
                    _player.Play(_manifest.FindBySlot(PetSlots.React), true);
                    return;
                case PetState.Dragging:
                    _player.Pause();
                    return;
                default:
                    _player.Play(_manifest.FindBySlot(PetSlots.Idle), restart);
                    _player.Resume();
                    return;
            }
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
