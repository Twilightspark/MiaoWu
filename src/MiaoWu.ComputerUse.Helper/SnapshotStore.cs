using System;
using MiaoWu.Core.ComputerUse;

namespace MiaoWu.ComputerUse.Helper
{
    /// <summary>
    /// 最近一次快照的几何信息。截图像素坐标必须靠它换算；窗口尺寸变了就要求重新观察。
    /// </summary>
    internal static class SnapshotStore
    {
        private static readonly object Gate = new object();
        private static SnapshotGeometry _last;

        public static void Remember(
            string snapshotId,
            string windowId,
            ComputerRect captureBounds,
            int imageWidth,
            int imageHeight,
            ComputerRect windowBounds)
        {
            lock (Gate)
            {
                _last = new SnapshotGeometry
                {
                    Id = snapshotId,
                    WindowId = windowId,
                    CaptureBounds = clone(captureBounds),
                    ImageWidth = imageWidth,
                    ImageHeight = imageHeight,
                    WindowBounds = clone(windowBounds),
                    CapturedAt = DateTime.UtcNow
                };
            }
        }

        public static SnapshotGeometry Get(string snapshotId)
        {
            lock (Gate)
            {
                if (_last == null)
                {
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(snapshotId)
                    && !string.Equals(_last.Id, snapshotId, StringComparison.Ordinal))
                {
                    return null;
                }

                return _last;
            }
        }

        public static void Clear()
        {
            lock (Gate)
            {
                _last = null;
            }
        }

        private static ComputerRect clone(ComputerRect rect)
        {
            return rect == null
                ? null
                : new ComputerRect
                {
                    Left = rect.Left,
                    Top = rect.Top,
                    Width = rect.Width,
                    Height = rect.Height
                };
        }
    }

    internal sealed class SnapshotGeometry
    {
        public string Id { get; set; }

        public string WindowId { get; set; }

        public ComputerRect CaptureBounds { get; set; }

        public int ImageWidth { get; set; }

        public int ImageHeight { get; set; }

        public ComputerRect WindowBounds { get; set; }

        public DateTime CapturedAt { get; set; }
    }
}
