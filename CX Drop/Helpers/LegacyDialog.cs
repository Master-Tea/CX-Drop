using System;
using System.Threading.Tasks;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace CX_Drop.Helpers
{
    internal enum LegacyDialogResult
    {
        None,
        Primary
    }

    // Uses only controls available in the oldest supported UWP versions.
    internal sealed class LegacyDialog
    {
        private readonly TaskCompletionSource<LegacyDialogResult> _completion = new TaskCompletionSource<LegacyDialogResult>();
        private Popup _popup;
        private Grid _surface;

        public string Title { get; set; }
        public object Content { get; set; }
        public string PrimaryButtonText { get; set; }
        public string CloseButtonText { get; set; }

        public Task<LegacyDialogResult> ShowAsync()
        {
            var bounds = Window.Current.Bounds;
            var width = Math.Max(280, Math.Min(640, bounds.Width - 48));
            var height = Math.Max(180, Math.Min(560, bounds.Height - 48));

            var root = new Grid
            {
                Width = bounds.Width,
                Height = bounds.Height,
                Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0))
            };
            root.Tapped += Root_Tapped;

            Brush background;
            if (!Application.Current.Resources.TryGetValue("ApplicationPageBackgroundThemeBrush", out var backgroundResource))
            {
                background = new SolidColorBrush(Colors.White);
            }
            else
            {
                background = backgroundResource as Brush ?? new SolidColorBrush(Colors.White);
            }

            _surface = new Grid
            {
                Width = width,
                MaxHeight = height,
                Background = background,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(24)
            };
            _surface.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _surface.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _surface.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _surface.Tapped += Surface_Tapped;

            var title = new TextBlock
            {
                Text = Title ?? string.Empty,
                FontSize = 20,
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 16)
            };
            Grid.SetRow(title, 0);
            _surface.Children.Add(title);

            var contentElement = Content as UIElement;
            if (contentElement == null)
            {
                contentElement = new TextBlock
                {
                    Text = Content == null ? string.Empty : Content.ToString(),
                    TextWrapping = TextWrapping.Wrap
                };
            }
            var contentFrameworkElement = contentElement as FrameworkElement;
            if (contentFrameworkElement != null)
            {
                contentFrameworkElement.MaxWidth = Math.Max(1, width - 48);
                contentFrameworkElement.MaxHeight = Math.Max(1, height - 120);
            }
            var contentPresenter = new ContentPresenter
            {
                Content = contentElement,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            Grid.SetRow(contentPresenter, 1);
            _surface.Children.Add(contentPresenter);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 20, 0, 0)
            };
            if (!string.IsNullOrEmpty(PrimaryButtonText))
            {
                var primary = new Button
                {
                    Content = PrimaryButtonText,
                    MinWidth = 88,
                    Margin = new Thickness(8, 0, 0, 0)
                };
                primary.Click += (sender, args) => Close(LegacyDialogResult.Primary);
                buttons.Children.Add(primary);
            }

            if (!string.IsNullOrEmpty(CloseButtonText) || string.IsNullOrEmpty(PrimaryButtonText))
            {
                var close = new Button
                {
                    Content = string.IsNullOrEmpty(CloseButtonText) ? "关闭" : CloseButtonText,
                    MinWidth = 88,
                    Margin = new Thickness(8, 0, 0, 0)
                };
                close.Click += (sender, args) => Close(LegacyDialogResult.None);
                buttons.Children.Add(close);
            }
            Grid.SetRow(buttons, 2);
            _surface.Children.Add(buttons);

            root.Children.Add(_surface);
            _popup = new Popup
            {
                Child = root,
                IsLightDismissEnabled = false,
                HorizontalOffset = 0,
                VerticalOffset = 0,
                IsOpen = true
            };
            _popup.Closed += Popup_Closed;
            return _completion.Task;
        }

        private void Root_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (e.OriginalSource == sender)
            {
                e.Handled = true;
            }
        }

        private void Surface_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
        }

        private void Popup_Closed(object sender, object e)
        {
            if (!_completion.Task.IsCompleted)
            {
                _completion.TrySetResult(LegacyDialogResult.None);
            }
        }

        private void Close(LegacyDialogResult result)
        {
            _completion.TrySetResult(result);
            if (_popup != null)
            {
                _popup.IsOpen = false;
            }
        }
    }
}
