using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MiaoWu.App.ViewModels;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 图片查看器：默认原始尺寸，宽或高超过窗口时自动缩放到适应大小；
    /// 滚轮以鼠标位置为中心缩放，工具条可放大 / 缩小 / 100% / 适应窗口。
    /// </summary>
    public partial class ImageDocumentView : UserControl
    {
        private const double WheelStep = 1.15;

        private ImageDocumentViewModel _viewModel;
        private bool _applyingFit;

        public ImageDocumentView()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            SizeChanged += OnSizeChanged;
            DataContextChanged += OnDataContextChanged;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ApplyFitIfNeeded();
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_viewModel != null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            }

            _viewModel = e.NewValue as ImageDocumentViewModel;
            if (_viewModel != null)
            {
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            }

            Dispatcher.BeginInvoke(new Action(ApplyFitIfNeeded), DispatcherPriority.Loaded);
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "IsFitToWindow" && _viewModel != null && _viewModel.IsFitToWindow)
            {
                ApplyFitIfNeeded();
            }
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_viewModel != null && _viewModel.IsFitToWindow)
            {
                ApplyFitIfNeeded();
            }
        }

        /// <summary>“适应窗口”：比原始尺寸大时不放大，保持 100%。</summary>
        private void ApplyFitIfNeeded()
        {
            if (_viewModel == null || _applyingFit || !_viewModel.IsFitToWindow)
            {
                return;
            }

            double viewportWidth = ImageScroller.ViewportWidth > 0
                ? ImageScroller.ViewportWidth
                : ImageScroller.ActualWidth;
            double viewportHeight = ImageScroller.ViewportHeight > 0
                ? ImageScroller.ViewportHeight
                : ImageScroller.ActualHeight;
            double fit = _viewModel.GetFitZoom(viewportWidth - 32, viewportHeight - 32);
            if (Math.Abs(fit - _viewModel.Zoom) < 0.005)
            {
                return;
            }

            _applyingFit = true;
            try
            {
                _viewModel.Zoom = fit;
            }
            finally
            {
                _applyingFit = false;
            }
        }

        /// <summary>滚轮缩放：以鼠标在图片上的位置为中心，缩放后把该点留在原地。</summary>
        private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_viewModel == null || e.Delta == 0)
            {
                return;
            }

            e.Handled = true;

            Point mouse = e.GetPosition(ImageScroller);
            double oldZoom = _viewModel.Zoom;
            double factor = e.Delta > 0 ? WheelStep : 1 / WheelStep;
            double newZoom = oldZoom * factor;
            if (newZoom < ImageDocumentViewModel.MinZoom)
            {
                newZoom = ImageDocumentViewModel.MinZoom;
            }
            else if (newZoom > ImageDocumentViewModel.MaxZoom)
            {
                newZoom = ImageDocumentViewModel.MaxZoom;
            }

            if (Math.Abs(newZoom - oldZoom) < 0.0001)
            {
                return;
            }

            double contentX = (ImageScroller.HorizontalOffset + mouse.X) / oldZoom;
            double contentY = (ImageScroller.VerticalOffset + mouse.Y) / oldZoom;

            _viewModel.IsFitToWindow = false;
            _viewModel.Zoom = newZoom;

            ImageScroller.UpdateLayout();
            ImageScroller.ScrollToHorizontalOffset(contentX * newZoom - mouse.X);
            ImageScroller.ScrollToVerticalOffset(contentY * newZoom - mouse.Y);
        }
    }
}
