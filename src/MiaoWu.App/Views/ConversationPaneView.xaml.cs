using System;
using System.Collections.Specialized;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MiaoWu.App.ViewModels;
using MiaoWu.Core.Input;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 右栏对话视图的纯视图逻辑：Enter 发送、Shift+Enter 换行、
    /// 消息流只在用户停在底部时跟随新内容；`/` 与 `@` 菜单的键盘路由也在这里，
    /// 焦点始终留在编辑器里（菜单 Popup 不抢焦点）。
    /// </summary>
    public partial class ConversationPaneView : UserControl
    {
        /// <summary>距底多少像素内仍算“贴底”，避免 1px 抖动导致跟随中断。</summary>
        private const double BottomTolerance = 6;

        private const int ComposerSettleMilliseconds = 180;

        /// <summary>轨最多占这么高，再多就在轨内滚动，不把短横压到输入卡上。</summary>
        private const double TurnRailMaxHeight = 420;

        /// <summary>预览浮层与消息流右缘的距离（轨右留白 10 + 轨宽 20 + 与短横留 10）。</summary>
        private const double TurnRailPreviewRight = 40;

        /// <summary>点短横跳转后，问题气泡离视口顶部留出的呼吸。</summary>
        private const double TurnRailJumpInset = 8;

        private ConversationViewModel _viewModel;
        private ScrollViewer _scroller;
        private bool _stickToBottom = true;
        private bool _scrollQueued;
        private bool _welcomeLayout;
        private bool _composerSettleQueued;
        private bool _turnRailRefreshQueued;
        private bool _turnRailActiveQueued;

        /// <summary>当前视口停在的那一轮提问；定位轨靠它把短横拉满。</summary>
        private UserChatItemViewModel _activeTurnUser;

        /// <summary>指针正停在定位轨的哪一枚短横上（鼠标移动只在这里换预览）。</summary>
        private TurnRailItemViewModel _hoveredTurnRailItem;

        /// <summary>读数明细的锚点：最近一次点击的 pill，面板左缘与它对齐。</summary>
        private Button _dockAnchorPill;

        public ConversationPaneView()
        {
            InitializeComponent();
            ModelPopup.CustomPopupPlacementCallback = PlaceModelPopup;
            PermissionPopup.CustomPopupPlacementCallback = PlacePermissionPopup;
            TriggerPopup.CustomPopupPlacementCallback = PlaceTriggerPopup;
            DockPopup.CustomPopupPlacementCallback = PlaceDockPopup;
            JobsPopup.CustomPopupPlacementCallback = PlaceJobsPopup;
            MessageArea.SizeChanged += OnMessageAreaSizeChanged;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            DataContextChanged += OnDataContextChanged;
        }

        /// <summary>供离屏快照探针读取输入框实际尺寸。</summary>
        public FrameworkElement InputShell
        {
            get { return RightInputShell; }
        }

        /// <summary>供离屏快照探针统计消息容器数量。</summary>
        public ListBox MessagesList
        {
            get { return MessageList; }
        }

        /// <summary>供离屏快照探针检查 `/` 与 `@` 补全菜单的位置与开关状态。</summary>
        public Popup ComposerMenuPopup
        {
            get { return TriggerPopup; }
        }

        /// <summary>供离屏快照探针检查输入框下方读数明细面板。</summary>
        public Popup ComposerDockPopup
        {
            get { return DockPopup; }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            MessageList.Loaded -= OnMessageListLoaded;
            MessageList.Loaded += OnMessageListLoaded;

            HookScroller();
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    HookScroller();
                    if (_stickToBottom)
                    {
                        ScrollToEnd();
                    }
                }),
                DispatcherPriority.Loaded);

            HookViewModel(DataContext as ConversationViewModel);
            UpdateTurnRailHeight();
            QueueTurnRailRefresh();
        }

        private void OnMessageListLoaded(object sender, RoutedEventArgs e)
        {
            HookScroller();
            if (_stickToBottom)
            {
                ScrollToEnd();
            }
        }

        private void HookScroller()
        {
            if (_scroller != null)
            {
                return;
            }

            _scroller = FindChild<ScrollViewer>(MessageList);
            if (_scroller != null)
            {
                _scroller.ScrollChanged += OnScrollChanged;
            }
        }

        private void OnItemsChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            // 欢迎态（0 条消息）→ 正常态：底部星号行会从 S 收成 0，输入卡正好下移 S。
            // 先记住这个像素高度，布局切换后再用等量 Y 偏移把整组送回旧位置，然后滑回 0。
            bool wasWelcome = _welcomeLayout;
            _welcomeLayout = _viewModel == null || _viewModel.IsEmpty;
            if (wasWelcome && !_welcomeLayout && e.Action != NotifyCollectionChangedAction.Reset)
            {
                double spacerHeight = WelcomeSpacerRow == null ? 0 : WelcomeSpacerRow.ActualHeight;
                if (spacerHeight > 1)
                {
                    QueueComposerSettle(-spacerHeight);
                }
            }

            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                // 会话切换 / 重放会把列表清空重建，新会话从底部开始看。
                _stickToBottom = true;
                QueueScrollToEnd();
                QueueTurnRailRefresh();
                return;
            }

            // 自己刚发出的提问一定可见；其余新增内容只在原本贴底时跟随。
            if (ContainsUserMessage(e.NewItems))
            {
                _stickToBottom = true;
            }

            if (_stickToBottom)
            {
                QueueScrollToEnd();
            }

            // 定位轨按提问列表派生：新增 / 清空（会话切换）都重建一次。
            QueueTurnRailRefresh();
        }

        /// <summary>
        /// 等布局落定后，把整组从旧位置（负偏移）平移回 0，形成“发送后从中间落回底部”的过渡。
        /// 只动画一个 Y 偏移，不改宽度或行高，避免文字在动画中反复重排。
        /// </summary>
        private void QueueComposerSettle(double offset)
        {
            if (_composerSettleQueued || Math.Abs(offset) < 1)
            {
                return;
            }

            _composerSettleQueued = true;
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    _composerSettleQueued = false;
                    if (!SystemParameters.ClientAreaAnimation || ComposerGroup == null)
                    {
                        return;
                    }

                    UpdateLayout();

                    var transform = ComposerGroup.RenderTransform as TranslateTransform;
                    if (transform == null)
                    {
                        transform = new TranslateTransform();
                        ComposerGroup.RenderTransform = transform;
                    }

                    transform.BeginAnimation(TranslateTransform.YProperty, null);
                    transform.Y = offset;

                    var animation = new DoubleAnimation
                    {
                        From = offset,
                        To = 0,
                        Duration = TimeSpan.FromMilliseconds(ComposerSettleMilliseconds),
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                        FillBehavior = FillBehavior.Stop
                    };
                    animation.Completed += (sender, args) =>
                    {
                        transform.BeginAnimation(TranslateTransform.YProperty, null);
                        transform.Y = 0;
                    };
                    transform.BeginAnimation(TranslateTransform.YProperty, animation);
                }),
                DispatcherPriority.Render);
        }

        private static bool ContainsUserMessage(System.Collections.IList items)
        {
            if (items == null)
            {
                return false;
            }

            foreach (object item in items)
            {
                if (item is UserChatItemViewModel)
                {
                    return true;
                }
            }

            return false;
        }

        private void ScrollToEnd()
        {
            HookScroller();
            if (_scroller != null)
            {
                _scroller.ScrollToEnd();
            }
        }

        /// <summary>合并同一轮布局里的多次跟随请求，避免流式输出时反复排队。</summary>
        private void QueueScrollToEnd()
        {
            if (_scrollQueued)
            {
                return;
            }

            _scrollQueued = true;
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    _scrollQueued = false;
                    ScrollToEnd();
                }),
                DispatcherPriority.Background);
        }

        private bool IsAtBottom()
        {
            if (_scroller == null)
            {
                return true;
            }

            double scrollable = _scroller.ScrollableHeight;
            return scrollable <= 0 || _scroller.VerticalOffset >= scrollable - BottomTolerance;
        }

        /// <summary>滚轮上滚时立即脱离贴底，后续流式内容不再把视口拽回底部。</summary>
        private void OnMessageListPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Delta > 0)
            {
                _stickToBottom = false;
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (_scroller != null)
            {
                _scroller.ScrollChanged -= OnScrollChanged;
                _scroller = null;
            }

            _scrollQueued = false;
            HookViewModel(null);
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            HookViewModel(e.NewValue as ConversationViewModel);
            _stickToBottom = true;
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    HookScroller();
                    UpdateTurnRailHeight();
                    QueueTurnRailRefresh();
                    QueueScrollToEnd();
                }),
                DispatcherPriority.Loaded);
        }

        private void HookViewModel(ConversationViewModel viewModel)
        {
            if (_viewModel != null)
            {
                _viewModel.ComposerFocusRequested -= OnComposerFocusRequested;
                _viewModel.MentionInsertRequested -= OnMentionInsertRequested;
            }

            if (_viewModel != null)
            {
                ((INotifyCollectionChanged)_viewModel.Items).CollectionChanged -= OnItemsChanged;
            }

            _viewModel = viewModel;
            _welcomeLayout = _viewModel == null || _viewModel.IsEmpty;
            _activeTurnUser = null;
            HideTurnRailPreview();

            if (_viewModel != null)
            {
                _viewModel.ComposerFocusRequested += OnComposerFocusRequested;
                _viewModel.MentionInsertRequested += OnMentionInsertRequested;
                ((INotifyCollectionChanged)_viewModel.Items).CollectionChanged += OnItemsChanged;
            }
        }

        private void OnComposerFocusRequested(object sender, EventArgs e)
        {
            if (ComposerBox != null)
            {
                ComposerBox.Focus();
                Keyboard.Focus(ComposerBox);
            }
        }

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_scroller == null)
            {
                return;
            }

            bool atBottom = IsAtBottom();

            if (e.VerticalChange < 0)
            {
                // 用户往上滚：立即脱离跟随，直到自己滚回底部。
                _stickToBottom = false;
            }
            else if (e.VerticalChange > 0)
            {
                _stickToBottom = atBottom;
            }
            else if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
            {
                _stickToBottom = atBottom;
            }

            // 内容长高（流式输出、工具输出展开）时，贴底就继续跟随；
            // 不贴底则保持用户当前的位置，不抢滚动条。
            if (_stickToBottom && !atBottom)
            {
                QueueScrollToEnd();
            }

            QueueActiveTurnUpdate();
        }

        private void OnMessageAreaSizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateTurnRailHeight();
        }

        /// <summary>定位轨最多占消息区高度减 64，再高就在轨内滚动。</summary>
        private void UpdateTurnRailHeight()
        {
            if (TurnRailScroller == null || MessageList == null)
            {
                return;
            }

            double available = MessageList.ActualHeight - 64;
            TurnRailScroller.MaxHeight = Math.Max(0, Math.Min(TurnRailMaxHeight, available));
        }

        /// <summary>合并同一轮布局里的多次重建请求（会话重放、流式新增会连续触发）。</summary>
        private void QueueTurnRailRefresh()
        {
            if (_turnRailRefreshQueued)
            {
                return;
            }

            _turnRailRefreshQueued = true;
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    _turnRailRefreshQueued = false;
                    if (_viewModel != null)
                    {
                        _viewModel.RefreshTurnRail();
                    }

                    if (_viewModel == null || !_viewModel.HasTurnRail)
                    {
                        HideTurnRailPreview();
                    }

                    UpdateTurnRailHeight();
                    UpdateActiveTurnRailItem();
                }),
                DispatcherPriority.Background);
        }

        /// <summary>滚动时合并高亮更新：一帧里只在停下后排一次「当前在哪一轮」。</summary>
        private void QueueActiveTurnUpdate()
        {
            if (_turnRailActiveQueued)
            {
                return;
            }

            _turnRailActiveQueued = true;
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    _turnRailActiveQueued = false;
                    UpdateActiveTurnRailItem();
                }),
                DispatcherPriority.Background);
        }

        /// <summary>
        /// 把视口顶上那一轮标成 active。锚点取已实体化的行（虚拟化下只有视口附近有容器），
        /// 再往回找最近的一条用户提问——视口停在同一轮的助手正文中间也能对上。
        /// </summary>
        private void UpdateActiveTurnRailItem()
        {
            if (_viewModel == null || _viewModel.TurnRailItems.Count == 0)
            {
                return;
            }

            HookScroller();
            if (_scroller == null)
            {
                return;
            }

            UserChatItemViewModel user = FindTopVisibleUser();
            if (user == null || ReferenceEquals(user, _activeTurnUser))
            {
                return;
            }

            _activeTurnUser = user;
            _viewModel.SetActiveTurn(user);
            BringActiveTurnMarkIntoView();
        }

        private UserChatItemViewModel FindTopVisibleUser()
        {
            if (_viewModel == null)
            {
                return null;
            }

            var panel = FindChild<VirtualizingStackPanel>(MessageList);
            if (panel == null)
            {
                return null;
            }

            int anchorIndex = -1;
            int topIndex = -1;
            double anchorY = double.NegativeInfinity;
            double topY = double.MaxValue;
            int count = VisualTreeHelper.GetChildrenCount(panel);
            for (int index = 0; index < count; index++)
            {
                var child = VisualTreeHelper.GetChild(panel, index) as FrameworkElement;
                if (child == null)
                {
                    continue;
                }

                int itemIndex = MessageList.ItemContainerGenerator.IndexFromContainer(child);
                if (itemIndex < 0 || itemIndex >= _viewModel.Items.Count)
                {
                    continue;
                }

                double y = child.TranslatePoint(new Point(0, 0), _scroller).Y;
                if (y <= TurnRailJumpInset && y > anchorY)
                {
                    anchorY = y;
                    anchorIndex = itemIndex;
                }

                if (y < topY)
                {
                    topY = y;
                    topIndex = itemIndex;
                }
            }

            if (anchorIndex < 0)
            {
                anchorIndex = topIndex;
            }

            for (int index = anchorIndex; index >= 0; index--)
            {
                var candidate = _viewModel.Items[index] as UserChatItemViewModel;
                if (candidate != null)
                {
                    return candidate;
                }
            }

            return null;
        }

        /// <summary>当前轮的短横跑出轨的可视范围时，把它带回来（不改变消息流的位置）。</summary>
        private void BringActiveTurnMarkIntoView()
        {
            if (TurnRailMarks == null || _viewModel == null)
            {
                return;
            }

            foreach (TurnRailItemViewModel item in _viewModel.TurnRailItems)
            {
                if (!item.IsActive)
                {
                    continue;
                }

                var mark = TurnRailMarks.ItemContainerGenerator.ContainerFromItem(item) as FrameworkElement;
                if (mark != null)
                {
                    mark.BringIntoView();
                }

                return;
            }
        }

        /// <summary>
        /// 指针在轨上移动：命中哪枚短横就预览哪一轮。整条轨只挂一个处理器，
        /// 相邻短横之间移动时不会先收起再弹出（逐枚 MouseEnter / Leave 会闪）。
        /// </summary>
        private void OnTurnRailMouseMove(object sender, MouseEventArgs e)
        {
            var element = e.OriginalSource as DependencyObject;
            Button mark = null;
            while (element != null && !ReferenceEquals(element, TurnRail))
            {
                mark = element as Button;
                if (mark != null)
                {
                    break;
                }

                element = VisualTreeHelper.GetParent(element);
            }

            var item = mark == null ? null : mark.DataContext as TurnRailItemViewModel;
            if (item == null)
            {
                HideTurnRailPreview();
                return;
            }

            if (ReferenceEquals(item, _hoveredTurnRailItem))
            {
                return;
            }

            _hoveredTurnRailItem = item;
            ShowTurnRailPreview(item, mark);
        }

        private void OnTurnRailMouseLeave(object sender, MouseEventArgs e)
        {
            HideTurnRailPreview();
        }

        private void ShowTurnRailPreview(TurnRailItemViewModel item, FrameworkElement mark)
        {
            if (item == null || _viewModel == null)
            {
                return;
            }

            TurnRailPreviewPrompt.Text = _viewModel.DescribeTurnPrompt(item.User);
            string response = _viewModel.DescribeTurnResponse(item.User);
            TurnRailPreviewResponse.Text = response;
            TurnRailPreviewResponse.Visibility = string.IsNullOrEmpty(response)
                ? Visibility.Collapsed
                : Visibility.Visible;
            TurnRailPreview.Visibility = Visibility.Visible;
            PlaceTurnRailPreview(mark);
        }

        private void HideTurnRailPreview()
        {
            _hoveredTurnRailItem = null;
            if (TurnRailPreview != null)
            {
                TurnRailPreview.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>预览贴着短横的中线浮在左侧，上下夹在消息区里，不越过输入卡。</summary>
        private void PlaceTurnRailPreview(FrameworkElement mark)
        {
            if (mark == null || MessageArea == null)
            {
                return;
            }

            TurnRailPreview.UpdateLayout();
            double previewHeight = TurnRailPreview.ActualHeight;
            double listHeight = MessageArea.ActualHeight;
            if (previewHeight <= 0 || listHeight <= 0)
            {
                return;
            }

            double center = mark.TranslatePoint(new Point(0, 0), MessageArea).Y + (mark.ActualHeight / 2);
            double top = center - (previewHeight / 2);
            top = Math.Max(0, Math.Min(Math.Max(0, listHeight - previewHeight), top));
            TurnRailPreview.Margin = new Thickness(0, top, TurnRailPreviewRight, 0);
        }

        private void OnTurnMarkClick(object sender, RoutedEventArgs e)
        {
            var mark = sender as FrameworkElement;
            var item = mark == null ? null : mark.DataContext as TurnRailItemViewModel;
            if (item == null)
            {
                return;
            }

            JumpToTurn(item);
        }

        /// <summary>
        /// 把某一轮提问滚到视口顶部：先让列表把它带进视口（虚拟化下容器此时才存在），
        /// 下一轮布局再对齐到顶部留 8px，并立刻把这一枚短横标成 active。
        /// </summary>
        private void JumpToTurn(TurnRailItemViewModel item)
        {
            if (item == null || item.User == null)
            {
                return;
            }

            _stickToBottom = false;
            _activeTurnUser = item.User;
            if (_viewModel != null)
            {
                _viewModel.SetActiveTurn(item.User);
            }

            MessageList.ScrollIntoView(item.User);
            AlignTurnToTop(item.User, 1);
        }

        /// <summary>把某一轮的容器对齐到视口顶部；容器还没实体化时下一轮再试。</summary>
        private void AlignTurnToTop(UserChatItemViewModel user, int retries)
        {
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    HookScroller();
                    if (user == null || _scroller == null)
                    {
                        return;
                    }

                    var container = MessageList.ItemContainerGenerator.ContainerFromItem(user) as FrameworkElement;
                    if (container == null)
                    {
                        if (retries > 0)
                        {
                            AlignTurnToTop(user, retries - 1);
                        }

                        return;
                    }

                    double y = container.TranslatePoint(new Point(0, 0), _scroller).Y;
                    double target = Math.Max(0, _scroller.VerticalOffset + y - TurnRailJumpInset);
                    if (Math.Abs(_scroller.VerticalOffset - target) > 0.5)
                    {
                        _scroller.ScrollToVerticalOffset(target);
                    }
                }),
                retries > 0 ? DispatcherPriority.Loaded : DispatcherPriority.Background);
        }

        private void OnComposerKeyDown(object sender, KeyEventArgs e)
        {
            // 输入法组词期间 WPF 报 ImeProcessed；不要把候选回车当成发送或菜单选中。
            if (e.Key == Key.ImeProcessed || e.Key == Key.System)
            {
                return;
            }

            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            ComposerTriggerViewModel menu = viewModel == null ? null : viewModel.ComposerTriggers;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

            if (menu != null && menu.IsOpen && !shift)
            {
                switch (e.Key)
                {
                    case Key.Down:
                        menu.Move(1);
                        e.Handled = true;
                        EnsureHighlightVisible();
                        return;

                    case Key.Up:
                        menu.Move(-1);
                        e.Handled = true;
                        EnsureHighlightVisible();
                        return;

                    case Key.Escape:
                        menu.Dismiss();
                        e.Handled = true;
                        return;

                    case Key.Tab:
                        if (ApplyComposerPick(menu.PickHighlighted(true)))
                        {
                            e.Handled = true;
                        }

                        return;

                    case Key.Enter:
                        if (ApplyComposerPick(menu.PickHighlighted(false)))
                        {
                            e.Handled = true;
                            return;
                        }

                        // 候选还没回来 / 没有高亮：吞掉回车，既不选中旧行也不发送。
                        e.Handled = true;
                        return;
                }
            }

            if (e.Key == Key.Escape)
            {
                if (menu != null)
                {
                    menu.Close(false);
                }

                return;
            }

            if (e.Key != Key.Enter)
            {
                return;
            }

            if (shift)
            {
                // 让 RichTextBox 插入新段落。
                return;
            }

            e.Handled = true;
            if (viewModel == null)
            {
                return;
            }

            // 裸命令（`/compact`、`/plan`、`/work`）在回车时消费 token 并执行，不进会话日志。
            ComposerCommand command;
            if (ComposerCommandCatalog.TryParseBareCommand(ComposerBox.PlainText, out command))
            {
                ComposerBox.ClearAll();
                viewModel.Draft = string.Empty;
                viewModel.ExecuteComposerCommand(command);
                return;
            }

            if (!string.IsNullOrWhiteSpace(viewModel.Draft)
                || viewModel.ComposerImages.Count > 0
                || viewModel.IsContinueMode)
            {
                viewModel.SendCommand.Execute(null);
            }

            _stickToBottom = true;
            if (_scroller != null)
            {
                _scroller.ScrollToEnd();
            }
        }

        /// <summary>草稿变化：同步 Draft / 引用集合，并重新检测触发 token。</summary>
        private void OnComposerDraftChanged(object sender, EventArgs e)
        {
            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            if (viewModel == null || ComposerBox == null)
            {
                return;
            }

            viewModel.SyncComposerMentions(ComposerBox.Mentions);
            viewModel.TrackComposer(ComposerBox.PlainText, ComposerBox.CaretOffset);
        }

        /// <summary>光标移动：同一 token 上移回来时按 dismissed 记忆决定是否重开菜单。</summary>
        private void OnComposerCaretMoved(object sender, EventArgs e)
        {
            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            if (viewModel == null || ComposerBox == null)
            {
                return;
            }

            viewModel.TrackComposer(ComposerBox.PlainText, ComposerBox.CaretOffset);
        }

        /// <summary>拖进输入框的文件：图片读成附件，其余插入引用 chip。</summary>
        private void OnComposerFilesDropped(object sender, MiaoWu.App.Controls.ComposerPathsEventArgs e)
        {
            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            if (viewModel == null || e == null)
            {
                return;
            }

            foreach (string path in e.Paths)
            {
                ComposerMention mention;
                string error;
                if (!viewModel.TryCreateComposerMention(path, out mention, out error))
                {
                    continue;
                }

                ComposerBox.InsertMentionAtCaret(mention);
            }

            viewModel.SyncComposerMentions(ComposerBox.Mentions);
            ComposerBox.Focus();
        }

        /// <summary>`+` 选完文件后，把引用逐个插到光标处。</summary>
        private void OnMentionInsertRequested(object sender, ConversationViewModel.ComposerMentionsEventArgs e)
        {
            if (e == null || ComposerBox == null)
            {
                return;
            }

            foreach (ComposerMention mention in e.Mentions)
            {
                ComposerBox.InsertMentionAtCaret(mention);
            }

            ComposerBox.Focus();
        }

        private void OnTriggerRowMouseMove(object sender, MouseEventArgs e)
        {
            var button = sender as Button;
            var row = button == null ? null : button.Tag as ComposerMenuRowViewModel;
            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            if (row == null || viewModel == null)
            {
                return;
            }

            viewModel.ComposerTriggers.Hover(row);
        }

        private void OnTriggerRowClick(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var row = button == null ? null : button.Tag as ComposerMenuRowViewModel;
            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            if (row == null || viewModel == null)
            {
                return;
            }

            ApplyComposerPick(viewModel.ComposerTriggers.PickRow(row));
            ComposerBox.Focus();
        }

        /// <summary>外部点击关闭菜单时，触发控制器也要一起收起来（并记住拒绝）。</summary>
        private void OnTriggerPopupClosed(object sender, EventArgs e)
        {
            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            if (viewModel != null && viewModel.ComposerTriggers.IsOpen)
            {
                viewModel.ComposerTriggers.Dismiss();
            }
        }

        /// <summary>窄宽度时收起速度 / 缓存命中，只留轮步与总 token。</summary>
        private void OnComposerDockSizeChanged(object sender, SizeChangedEventArgs e)
        {
            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            if (viewModel != null)
            {
                viewModel.ComposerDock.SetCompact(e.NewSize.Width < 396);
            }
        }

        /// <summary>读数 pill：点开对应明细；再点同一个收起，同一时刻只开一个面板。</summary>
        private void OnDockPillClick(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            if (button == null || viewModel == null)
            {
                return;
            }

            ComposerDockPanel panel;
            string tag = button.Tag as string;
            if (string.Equals(tag, "Usage", StringComparison.Ordinal))
            {
                panel = ComposerDockPanel.Usage;
            }
            else if (string.Equals(tag, "Context", StringComparison.Ordinal))
            {
                panel = ComposerDockPanel.Context;
            }
            else
            {
                panel = ComposerDockPanel.Stats;
            }

            // 明细跟着被点的 pill 走：换 panel 时重新落位，而不是停在第一颗 pill 上方。
            _dockAnchorPill = button;
            viewModel.ComposerDock.Toggle(panel);
            RepositionDockPopup();
        }

        /// <summary>
        /// 自定义落位只在目标重新布局时才重算；换 pill 时读数行尺寸没变，
        /// 用一次 0.5 → 0 的偏移抖动把同一帧里的落位再算一遍（不产生可见位移）。
        /// </summary>
        private void RepositionDockPopup()
        {
            if (!DockPopup.IsOpen)
            {
                return;
            }

            DockPopup.HorizontalOffset = 0.5;
            DockPopup.HorizontalOffset = 0;
        }

        /// <summary>点外部或再次点击 pill 关闭面板时，视图模型也要归位。</summary>
        private void OnDockPopupClosed(object sender, EventArgs e)
        {
            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            if (viewModel != null)
            {
                viewModel.ComposerDock.Close();
            }
        }

        /// <summary>Esc 关闭读数面板并把焦点还给输入框。</summary>
        private void OnDockKeyDown(object sender, KeyEventArgs e)
        {
            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            if (viewModel == null || !viewModel.ComposerDock.IsOpen)
            {
                return;
            }

            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                viewModel.ComposerDock.Close();
                if (ComposerBox != null)
                {
                    ComposerBox.Focus();
                }
            }
        }

        /// <summary>
        /// 焦点离开编辑器（点到消息流、模型按钮等）时收起菜单；点输入卡自身不触发，
        /// 所以 StaysOpen=True，不靠 Popup 自己判断“外面”。
        /// </summary>
        private void OnComposerLostFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            if (viewModel == null || !viewModel.ComposerTriggers.IsOpen)
            {
                return;
            }

            var target = e.NewFocus as DependencyObject;
            if (target != null && (ComposerBox.IsAncestorOf(target) || target == ComposerBox))
            {
                return;
            }

            viewModel.ComposerTriggers.Dismiss();
        }

        /// <summary>把一个菜单动作落到编辑器 / 会话上；返回是否真的做了事。</summary>
        private bool ApplyComposerPick(ComposerPickResult pick)
        {
            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            if (pick == null || pick.Kind == ComposerPickKind.None || viewModel == null)
            {
                return false;
            }

            switch (pick.Kind)
            {
                case ComposerPickKind.Command:
                    ComposerBox.ReplaceHit(pick.Hit, string.Empty);
                    viewModel.Draft = ComposerBox.PlainText;
                    viewModel.ExecuteComposerCommand(pick.Command);
                    return true;

                case ComposerPickKind.Text:
                    ComposerBox.ReplaceHit(pick.Hit, pick.Text);
                    viewModel.Draft = ComposerBox.PlainText;
                    if (pick.ContinueMenu)
                    {
                        // 目录下钻：菜单不关，下一次击键继续命中同一个引号 token。
                        viewModel.TrackComposer(ComposerBox.PlainText, ComposerBox.CaretOffset);
                    }

                    return true;

                case ComposerPickKind.Mention:
                    ComposerBox.InsertMention(pick.Hit, pick.Mention);
                    viewModel.SyncComposerMentions(ComposerBox.Mentions);
                    if (pick.Mention != null && pick.Mention.Kind == ComposerMentionKind.Image)
                    {
                        viewModel.AttachImageForMention(pick.Mention);
                    }

                    return true;
            }

            return false;
        }

        /// <summary>↑ / ↓ 之后把高亮行滚进菜单视口（菜单本身不抢焦点）。</summary>
        private void EnsureHighlightVisible()
        {
            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            if (viewModel == null)
            {
                return;
            }

            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    foreach (ComposerMenuRowViewModel row in viewModel.ComposerTriggers.Rows)
                    {
                        if (row.IsHeader || !row.IsHighlighted)
                        {
                            continue;
                        }

                        var container = TriggerRows.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement;
                        if (container != null)
                        {
                            container.BringIntoView();
                        }

                        break;
                    }
                }),
                DispatcherPriority.Background);
        }

        /// <summary>会话头的任务 chip：↓ 打开下拉并把焦点送到第一行动作；Esc 在菜单里收起。</summary>
        private void OnJobsChipKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Down)
            {
                return;
            }

            var viewModel = DataContext as ConversationViewModel;
            if (viewModel == null || !viewModel.HasJobs)
            {
                return;
            }

            viewModel.IsJobsOpen = true;
            e.Handled = true;
            Dispatcher.BeginInvoke(
                new Action(FocusFirstJobAction),
                DispatcherPriority.Input);
        }

        /// <summary>
        /// 下拉里的第一颗按钮（「输出」）。Popup 里的控件不在会话头的 Tab 序列里，
        /// 所以用 ↓ 打开时必须显式给一个落点。
        /// </summary>
        private void FocusFirstJobAction()
        {
            FrameworkElement root = JobsPopup.Child as FrameworkElement;
            if (root == null)
            {
                return;
            }

            Button first = FindFirstButton(root);
            if (first != null)
            {
                first.Focus();
            }
        }

        private static Button FindFirstButton(DependencyObject root)
        {
            var button = root as Button;
            if (button != null && button.IsVisible && button.IsEnabled)
            {
                return button;
            }

            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                Button found = FindFirstButton(VisualTreeHelper.GetChild(root, i));
                if (found != null)
                {
                    return found;
                }
            }

            return null;
        }

        /// <summary>任务下拉里按 Esc 收起并把焦点还给 chip；点外部仍由 Popup 自己关。</summary>
        private void OnJobsPopupKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape)
            {
                return;
            }

            var viewModel = DataContext as ConversationViewModel;
            if (viewModel != null)
            {
                viewModel.IsJobsOpen = false;
            }

            JobsChip.Focus();
            e.Handled = true;
        }

        /// <summary>会话头「更多」左键打开与左栏会话行共用的菜单。</summary>
        private void OnMoreClick(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null || button.ContextMenu == null)
            {
                return;
            }

            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.Placement = PlacementMode.Bottom;
            button.ContextMenu.IsOpen = true;
        }

        private void OnModelPickerClick(object sender, RoutedEventArgs e)
        {
            var viewModel = DataContext as ConversationViewModel;
            if (viewModel == null)
            {
                return;
            }

            if (ModelPopup.IsOpen)
            {
                ModelPopup.IsOpen = false;
                return;
            }

            // 每次点开都回到第一级（模型 / 推理等级），不记住上次翻到的那一层。
            viewModel.ResetModelMenu();

            // 点击本身会完成一次鼠标捕获；立即打开会被 StaysOpen=False 当成外部点击关掉。
            Dispatcher.BeginInvoke(
                new Action(() => ModelPopup.IsOpen = true),
                System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>推理等级行点击：记下选择并收起菜单（和模型行同一套点击语义）。</summary>
        private void OnReasoningRowClick(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var level = button == null ? null : button.Tag as ReasoningLevel;
            var viewModel = DataContext as ConversationViewModel;
            if (level != null && viewModel != null)
            {
                viewModel.SelectReasoning(level);
            }

            ModelPopup.IsOpen = false;
        }

        private void OnShowModelListClick(object sender, RoutedEventArgs e)
        {
            var viewModel = DataContext as ConversationViewModel;
            if (viewModel == null)
            {
                return;
            }

            viewModel.ShowModelList();
        }

        private void OnShowReasoningListClick(object sender, RoutedEventArgs e)
        {
            var viewModel = DataContext as ConversationViewModel;
            if (viewModel == null)
            {
                return;
            }

            viewModel.ShowReasoningList();
        }

        private void OnModelMenuBackClick(object sender, RoutedEventArgs e)
        {
            var viewModel = DataContext as ConversationViewModel;
            if (viewModel == null)
            {
                return;
            }

            viewModel.BackToModelRoot();
        }

        private void OnModelRowClick(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var option = button == null ? null : button.Tag as ModelOption;
            var viewModel = DataContext as ConversationViewModel;
            if (option == null || viewModel == null)
            {
                return;
            }

            viewModel.SelectModel(option);
            ModelPopup.IsOpen = false;
        }

        private void OnOpenModelSettingsClick(object sender, RoutedEventArgs e)
        {
            var viewModel = DataContext as ConversationViewModel;
            ModelPopup.IsOpen = false;
            if (viewModel != null)
            {
                viewModel.OpenSettingsCommand.Execute(null);
            }
        }

        /// <summary>权限胶囊：点开 / 收起单级菜单；每次打开都从当前档位重新渲染勾选。</summary>
        private void OnPermissionPickerClick(object sender, RoutedEventArgs e)
        {
            if (PermissionPopup.IsOpen)
            {
                PermissionPopup.IsOpen = false;
                return;
            }

            // 点击本身会完成一次鼠标捕获；立即打开会被 StaysOpen=False 当成外部点击关掉。
            Dispatcher.BeginInvoke(
                new Action(() => PermissionPopup.IsOpen = true),
                DispatcherPriority.Input);
        }

        /// <summary>
        /// 权限行点击：计划模式与两档权限互斥。选计划模式只切只读运行方式（不改权限档位）；
        /// 选任一权限档位会先退出计划模式，再走档位（完全权限还要过二次确认）。
        /// 无论确认与否都收起菜单。
        /// </summary>
        private void OnPermissionRowClick(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var choice = button == null ? null : button.Tag as PermissionChoice;
            var viewModel = DataContext as ConversationViewModel;

            // 先收起菜单再走确认：确认浮层是全窗遮罩，别让菜单悬在它上面。
            PermissionPopup.IsOpen = false;

            if (choice == null || viewModel == null)
            {
                return;
            }

            if (choice.IsPlanMode)
            {
                viewModel.SetPlanMode(true);
                return;
            }

            // 先把档位切成功（完全权限要过确认），再退出计划模式：
            // 取消确认时不能把用户留在“已退出计划模式”的中间态里。
            if (viewModel.SelectPermissionMode(choice.Mode))
            {
                viewModel.SetPlanMode(false);
            }
        }

        /// <summary>
        /// 模型菜单向上展开，右缘与模型按钮对齐，避免在右栏贴边处被裁掉；
        /// 上方空间不足时由 WPF 顺次回退到按钮下方，不会顶出屏幕。
        /// </summary>
        private static CustomPopupPlacement[] PlaceModelPopup(
            Size popupSize,
            Size targetSize,
            Point offset)
        {
            const double gap = 6;
            double x = targetSize.Width - popupSize.Width;
            return new[]
            {
                new CustomPopupPlacement(
                    new Point(x, -popupSize.Height - gap),
                    PopupPrimaryAxis.Horizontal),
                new CustomPopupPlacement(
                    new Point(x, targetSize.Height + gap),
                    PopupPrimaryAxis.Horizontal)
            };
        }

        /// <summary>
        /// 权限菜单向上展开，左缘与胶囊对齐（胶囊在左侧，右对齐会伸出输入卡）；
        /// 上方空间不足时由 WPF 回退到胶囊下方。
        /// </summary>
        private static CustomPopupPlacement[] PlacePermissionPopup(
            Size popupSize,
            Size targetSize,
            Point offset)
        {
            const double gap = 6;
            return new[]
            {
                new CustomPopupPlacement(
                    new Point(0, -popupSize.Height - gap),
                    PopupPrimaryAxis.Vertical),
                new CustomPopupPlacement(
                    new Point(0, targetSize.Height + gap),
                    PopupPrimaryAxis.Vertical)
            };
        }

        /// <summary>
        /// 任务下拉向下展开、右缘与 chip 对齐；下方空间不足时回退到 chip 上方。
        /// </summary>
        private static CustomPopupPlacement[] PlaceJobsPopup(
            Size popupSize,
            Size targetSize,
            Point offset)
        {
            const double gap = 4;
            double x = targetSize.Width - popupSize.Width;
            return new[]
            {
                new CustomPopupPlacement(
                    new Point(x, targetSize.Height + gap),
                    PopupPrimaryAxis.Horizontal),
                new CustomPopupPlacement(
                    new Point(x, -popupSize.Height - gap),
                    PopupPrimaryAxis.Horizontal)
            };
        }

        /// <summary>
        /// 读数明细像模型菜单一样向上弹出：底边在读数行上方 6px、水平居中对着被点的 pill，
        /// 越界时贴住读数行两侧；上方放不下时回退到读数行下方。
        /// </summary>
        private CustomPopupPlacement[] PlaceDockPopup(
            Size popupSize,
            Size targetSize,
            Point offset)
        {
            const double gap = 6;

            // 自定义落位的回调坐标是 Popup 的屏幕坐标系，高 DPI 下是设备像素；
            // 元素 ActualWidth/Height 却是 DIP。用读数行自身的尺寸反推缩放，避免混用。
            double scale = ComposerDockRowHost != null && ComposerDockRowHost.ActualHeight > 0
                ? targetSize.Height / ComposerDockRowHost.ActualHeight
                : 1;
            if (scale <= 0)
            {
                scale = 1;
            }

            double x = DockAnchorLeft(popupSize.Width / scale) * scale;
            double gapPixels = gap * scale;
            return new[]
            {
                new CustomPopupPlacement(
                    new Point(x, -popupSize.Height - gapPixels),
                    PopupPrimaryAxis.Horizontal),
                new CustomPopupPlacement(
                    new Point(x, targetSize.Height + gapPixels),
                    PopupPrimaryAxis.Horizontal)
            };
        }

        /// <summary>
        /// 面板左缘在读数行里的位置：右缘对齐被点 pill 的右缘（与模型菜单同一套对齐），
        /// 再夹在读数行内；面板比读数行还宽时贴左。
        /// </summary>
        private double DockAnchorLeft(double popupWidth)
        {
            if (_dockAnchorPill == null || ComposerDockRowHost == null)
            {
                return 0;
            }

            Point pill = _dockAnchorPill.TranslatePoint(new Point(0, 0), ComposerDockRowHost);
            double right = pill.X + _dockAnchorPill.ActualWidth;
            double hostWidth = ComposerDockRowHost.ActualWidth;
            double maxLeft = Math.Max(0, hostWidth - popupWidth);
            return Math.Min(Math.Max(0, right - popupWidth), maxLeft);
        }

        /// <summary>触发菜单向上展开、左缘与输入卡对齐；上方放不下时回退到输入卡下方。</summary>
        private static CustomPopupPlacement[] PlaceTriggerPopup(
            Size popupSize,
            Size targetSize,
            Point offset)
        {
            const double gap = 4;
            return new[]
            {
                new CustomPopupPlacement(
                    new Point(0, -popupSize.Height - gap),
                    PopupPrimaryAxis.Vertical),
                new CustomPopupPlacement(
                    new Point(0, targetSize.Height + gap),
                    PopupPrimaryAxis.Vertical)
            };
        }

        private void OnRenameKeyDown(object sender, KeyEventArgs e)
        {
            ConversationViewModel viewModel = DataContext as ConversationViewModel;
            if (viewModel == null)
            {
                return;
            }

            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                viewModel.CommitRenameCommand.Execute(null);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                viewModel.CancelRenameCommand.Execute(null);
            }
        }

        /// <summary>进入排队消息的行内编辑后把焦点交给输入框，并把全文选中方便整体替换。</summary>
        private void OnQueueEditorLoaded(object sender, RoutedEventArgs e)
        {
            FocusQueueEditor(sender as TextBox);
        }

        /// <summary>编辑行从隐藏变可见时再抢一次焦点（模板加载时它还是收起状态）。</summary>
        private void OnQueueEditorVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is bool && (bool)e.NewValue)
            {
                FocusQueueEditor(sender as TextBox);
            }
        }

        private static void FocusQueueEditor(TextBox box)
        {
            if (box == null || !box.IsVisible)
            {
                return;
            }

            box.Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    if (box.IsVisible)
                    {
                        box.Focus();
                        box.SelectAll();
                    }
                }),
                DispatcherPriority.Input);
        }

        /// <summary>排队消息行内编辑：Enter 保存、Shift+Enter 换行、Esc 取消。</summary>
        private void OnQueueEditorKeyDown(object sender, KeyEventArgs e)
        {
            // 输入法组词期间 WPF 报 ImeProcessed；候选回车不能当成保存。
            if (e.Key == Key.ImeProcessed || e.Key == Key.System)
            {
                return;
            }

            var box = sender as TextBox;
            var row = box == null ? null : box.DataContext as QueuedPromptViewModel;
            var viewModel = DataContext as ConversationViewModel;
            if (row == null || viewModel == null)
            {
                return;
            }

            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                e.Handled = true;
                viewModel.SaveQueuedPromptEditCommand.Execute(row);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                viewModel.CancelQueuedPromptEditCommand.Execute(row);
            }
        }

        /// <summary>改动卡片文件行：悬停 500ms 后弹 diff 预览（计时与请求都在卡片里）。</summary>
        private void OnTurnChangeRowEnter(object sender, MouseEventArgs e)
        {
            var element = sender as FrameworkElement;
            var row = element == null ? null : element.DataContext as TurnChangedFileViewModel;
            if (row != null && row.Owner != null)
            {
                row.Owner.SchedulePreview(row);
            }
        }

        /// <summary>离开文件行：取消还没触发的预览请求，并关掉已弹出的预览。</summary>
        private void OnTurnChangeRowLeave(object sender, MouseEventArgs e)
        {
            var element = sender as FrameworkElement;
            var row = element == null ? null : element.DataContext as TurnChangedFileViewModel;
            if (row != null && row.Owner != null)
            {
                row.Owner.CancelPreview();
            }
        }

        private static T FindChild<T>(DependencyObject parent) where T : DependencyObject        {
            if (parent == null)
            {
                return null;
            }

            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                T match = child as T;
                if (match != null)
                {
                    return match;
                }

                T nested = FindChild<T>(child);
                if (nested != null)
                {
                    return nested;
                }
            }

            return null;
        }
    }
}
