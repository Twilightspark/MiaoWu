using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using MiaoWu.Core.Pets;

namespace MiaoWu.App.Pet
{
    /// <summary>
    /// 雪碧图播放器：一张 <see cref="ImageBrush"/> 用 <c>Viewbox</c> 只显示某一帧，
    /// 所以整条片段只有一张位图，不给每帧建 <c>CroppedBitmap</c>。
    ///
    /// 播放位置按「开始到现在过了多久」算，而不是每次 Tick 加一帧：
    /// DispatcherTimer 会晚到几十毫秒，累加式会在长片段里越走越慢。
    /// 切片段用 120ms 交叉淡化，两份画刷轮流当主画刷。
    /// </summary>
    public sealed class PetFramePlayer : IDisposable
    {
        private const int CrossfadeMilliseconds = 120;

        private readonly Rectangle _primary;
        private readonly Rectangle _secondary;
        private readonly ImageBrush _primaryBrush;
        private readonly ImageBrush _secondaryBrush;
        private readonly DispatcherTimer _timer;
        private readonly DispatcherTimer _fadeTimer;
        private readonly Stopwatch _clock = new Stopwatch();
        private readonly Dictionary<string, BitmapSource> _sheets =
            new Dictionary<string, BitmapSource>(StringComparer.Ordinal);

        private Rectangle _activeLayer;
        private Rectangle _fadingOutLayer;
        private ImageBrush _activeBrush;
        private PetClip _clip;
        private int _frame;
        private bool _completed;
        private bool _disposed;

        public PetFramePlayer(
            Rectangle primary,
            Rectangle secondary,
            ImageBrush primaryBrush,
            ImageBrush secondaryBrush)
        {
            _primary = primary ?? throw new ArgumentNullException(nameof(primary));
            _secondary = secondary ?? throw new ArgumentNullException(nameof(secondary));
            _primaryBrush = primaryBrush ?? throw new ArgumentNullException(nameof(primaryBrush));
            _secondaryBrush = secondaryBrush ?? throw new ArgumentNullException(nameof(secondaryBrush));

            _timer = new DispatcherTimer(DispatcherPriority.Render);
            _timer.Tick += OnTick;

            // 淡化同时用一个一次性计时器收尾：动画时钟在窗口不可见或关闭系统动效时不会走，
            // 只靠 DoubleAnimation 会出现「旧片段一直盖在上面」。计时器保证终态一定落地。
            _fadeTimer = new DispatcherTimer(DispatcherPriority.Render);
            _fadeTimer.Interval = TimeSpan.FromMilliseconds(CrossfadeMilliseconds + 30);
            _fadeTimer.Tick += OnFadeTick;
        }

        /// <summary>非循环片段走到最后一帧时触发一次。</summary>
        public event EventHandler Completed;

        public PetClip CurrentClip
        {
            get { return _clip; }
        }

        public int CurrentFrame
        {
            get { return _frame; }
        }

        /// <summary>当前帧的占用格；命中测试用它，片段为空时返回 null。</summary>
        public PetFrameMask CurrentMask
        {
            get { return _clip == null ? null : _clip.MaskAt(_frame); }
        }

        /// <summary>
        /// 切到指定片段。已经在播同一条就什么都不做（loop 片段不会被打断重播）；
        /// 传 restart 可以强制从头播放。
        /// </summary>
        public void Play(PetClip clip, bool restart = false)
        {
            if (clip == null || clip.Frames <= 0)
            {
                return;
            }

            if (!restart && ReferenceEquals(clip, _clip))
            {
                return;
            }

            BitmapSource sheet;
            try
            {
                sheet = LoadSheet(clip);
            }
            catch (Exception)
            {
                return;
            }

            Rectangle targetLayer;
            ImageBrush targetBrush;
            if (_activeLayer == null)
            {
                targetLayer = _primary;
                targetBrush = _primaryBrush;
                targetLayer.BeginAnimation(UIElement.OpacityProperty, null);
                targetLayer.Opacity = 1;
                _secondary.Opacity = 0;
            }
            else
            {
                // 先结束上一次还没走完的淡化，免得三层叠在一起。
                CompleteFade();

                targetLayer = ReferenceEquals(_activeLayer, _primary) ? _secondary : _primary;
                targetBrush = ReferenceEquals(targetLayer, _primary) ? _primaryBrush : _secondaryBrush;
                targetLayer.Opacity = 0;
                FadeTo(targetLayer, 1.0);
                _fadingOutLayer = _activeLayer;
                FadeTo(_activeLayer, 0.0);
                _fadeTimer.Stop();
                _fadeTimer.Start();
            }

            targetBrush.ImageSource = sheet;
            targetBrush.Viewbox = FrameRect(clip, 0);

            _activeLayer = targetLayer;
            _activeBrush = targetBrush;
            _clip = clip;
            _frame = 0;
            _completed = false;
            _clock.Restart();

            _timer.Stop();
            _timer.Interval = clip.FrameInterval;
            _timer.Start();
        }

        /// <summary>停在当前帧（拖拽时用），保留画刷，切回来时不会闪一下。</summary>
        public void Pause()
        {
            _timer.Stop();
            _clock.Stop();
        }

        public void Resume()
        {
            if (_clip == null || _completed || _disposed)
            {
                return;
            }

            _clock.Start();
            _timer.Start();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _timer.Stop();
                _timer.Tick -= OnTick;
                _fadeTimer.Stop();
                _fadeTimer.Tick -= OnFadeTick;
                _primaryBrush.ImageSource = null;
                _secondaryBrush.ImageSource = null;
                _sheets.Clear();
            }
            catch (Exception)
            {
            }
        }

        private void OnFadeTick(object sender, EventArgs e)
        {
            _fadeTimer.Stop();
            CompleteFade();
        }

        /// <summary>
        /// 把淡化强制推到终态：退场层透明、在场层不透明，两边的动画都摘掉。
        /// 动画时钟不推进时（窗口隐藏、系统关掉动效、离屏渲染）也能得到正确画面。
        /// </summary>
        private void CompleteFade()
        {
            Rectangle outgoing = _fadingOutLayer;
            _fadingOutLayer = null;

            if (outgoing != null && !ReferenceEquals(outgoing, _activeLayer))
            {
                outgoing.BeginAnimation(UIElement.OpacityProperty, null);
                outgoing.Opacity = 0;
            }

            if (_activeLayer != null)
            {
                _activeLayer.BeginAnimation(UIElement.OpacityProperty, null);
                _activeLayer.Opacity = 1;
            }
        }

        private void OnTick(object sender, EventArgs e)
        {
            PetClip clip = _clip;
            if (clip == null || _disposed)
            {
                _timer.Stop();
                return;
            }

            TimeSpan interval = clip.FrameInterval;
            double elapsedMs = _clock.Elapsed.TotalMilliseconds;
            int index = interval.TotalMilliseconds <= 0
                ? 0
                : (int)(elapsedMs / interval.TotalMilliseconds);

            if (clip.Loop)
            {
                index = index % clip.Frames;
            }
            else if (index >= clip.Frames)
            {
                index = clip.Frames - 1;
                _timer.Stop();
                _clock.Stop();

                if (!_completed)
                {
                    _completed = true;
                    // 推迟一轮再通知：宿主会在回调里切到 idle，不能在上面的状态里重入。
                    RaiseCompletedLater();
                }
            }

            if (index != _frame)
            {
                _frame = index;
                if (_activeBrush != null)
                {
                    _activeBrush.Viewbox = FrameRect(clip, index);
                }
            }
        }

        private void RaiseCompletedLater()
        {
            Dispatcher dispatcher = _timer.Dispatcher;
            if (dispatcher == null)
            {
                return;
            }

            dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    EventHandler handler = Completed;
                    if (handler != null)
                    {
                        handler(this, EventArgs.Empty);
                    }
                }));
        }

        private static Rect FrameRect(PetClip clip, int index)
        {
            return new Rect((double)clip.Width * index, 0, clip.Width, clip.Height);
        }

        private static void FadeTo(UIElement layer, double opacity)
        {
            var animation = new DoubleAnimation
            {
                To = opacity,
                Duration = new Duration(TimeSpan.FromMilliseconds(CrossfadeMilliseconds)),
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };

            layer.BeginAnimation(UIElement.OpacityProperty, animation, HandoffBehavior.SnapshotAndReplace);
        }

        private BitmapSource LoadSheet(PetClip clip)
        {
            BitmapSource cached;
            if (_sheets.TryGetValue(clip.SheetPath, out cached))
            {
                return cached;
            }

            if (!File.Exists(clip.SheetPath))
            {
                throw new FileNotFoundException("雪碧图不存在。", clip.SheetPath);
            }

            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(clip.SheetPath, UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.EndInit();
            image.Freeze();

            _sheets[clip.SheetPath] = image;
            return image;
        }
    }
}
