using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MiaoWu.App.ViewModels;

namespace MiaoWu.App.Views
{
    /// <summary>SVG 图片查看器：与位图查看器同一套缩放手感（原始尺寸 → 超出窗口时适应 → 滚轮缩放）。</summary>
    public partial class SvgDocumentView : UserControl
    {
        private const double WheelStep = 1.15;

        private SvgDocumentViewModel _viewModel;
        private bool _applyingFit;

        public SvgDocumentView()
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

            _viewModel = e.NewValue as SvgDocumentViewModel;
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
