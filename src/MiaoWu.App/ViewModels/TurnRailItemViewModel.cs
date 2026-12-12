using MiaoWu.App.Mvvm;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 消息流右缘「历史问答定位轨」上的一枚短横：一条用户提问（一轮对话）。
    /// 定位轨只按提问序号排固定节距，与消息实际高度无关；点击把这一轮提问滚到视口顶部。
    /// </summary>
    public sealed class TurnRailItemViewModel : ObservableObject
    {
        private bool _isActive;

        public TurnRailItemViewModel(UserChatItemViewModel user, int turn)
        {
            User = user;
            Turn = turn;
        }

        /// <summary>定位锚点：这一轮在消息列表里的那条用户提问。</summary>
        public UserChatItemViewModel User { get; }

        /// <summary>第几轮（从 1 起），只用于读屏与预览兜底文案。</summary>
        public int Turn { get; }

        /// <summary>当前视口停在这一轮：短横拉满并换用主文字色。</summary>
        public bool IsActive
        {
            get { return _isActive; }
            set { SetProperty(ref _isActive, value); }
        }

        /// <summary>读屏文案：定位轨是纯图标，必须自己说清跳到哪一轮。</summary>
        public string AutomationName
        {
            get { return "跳到第 " + Turn + " 轮提问"; }
        }
    }
}
