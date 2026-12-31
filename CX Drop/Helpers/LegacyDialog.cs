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
            var width = Math.Max(1, Math.Min(480, bounds.Width - 24));
            var height = Math.Max(1, Math.Min(560, bounds.Height - 24));

            var root = new Grid
            {
                Width = bounds.Width,
                Height = bounds.Height,
                Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0))
            };
            root.Tapped += Root_Tapped;

            var background = (Window.Current.Content as Frame)?.Content is Page page ? page.Background : null;
            if (background == null)
            {
                var settings = new Windows.UI.ViewManagement.UISettings();
                background = new SolidColorBrush(settings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Background));
            }

            _surface = new Grid
            {
                Width = width,
                MaxHeight = height,
                Background = background,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(16)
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
                contentElement = new ScrollViewer
                {
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    HorizontalScrollMode = ScrollMode.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = new TextBlock { Text = Content?.ToString() ?? string.Empty, TextWrapping = TextWrapping.Wrap }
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

            var buttons = new Grid { Margin = new Thickness(0, 16, 0, 0) };
            buttons.ColumnDefinitions.Add(new ColumnDefinition());
            buttons.ColumnDefinitions.Add(new ColumnDefinition());
            if (!string.IsNullOrEmpty(PrimaryButtonText))
            {
                var primary = new Button
                {
                    Content = new TextBlock { Text = PrimaryButtonText, TextWrapping = TextWrapping.Wrap },
                    MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(4), Margin = new Thickness(0, 0, 4, 0)
                };
                primary.Click += (sender, args) => Close(LegacyDialogResult.Primary);
                buttons.Children.Add(primary);
            }

            if (!string.IsNullOrEmpty(CloseButtonText) || string.IsNullOrEmpty(PrimaryButtonText))
            {
                var close = new Button
                {
                    Content = new TextBlock { Text = string.IsNullOrEmpty(CloseButtonText) ? "关闭" : CloseButtonText, TextWrapping = TextWrapping.Wrap },
                    MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(4), Margin = new Thickness(4, 0, 0, 0)
                };
                Grid.SetColumn(close, 1);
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
