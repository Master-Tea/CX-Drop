using System;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;

namespace CX_Drop
{
    public sealed partial class AppShell : Page
    {
        public AppShell()
        {
            this.InitializeComponent();

            // Avoid runtime-only initialization in design mode (prevents designer crashes)
            if (Windows.ApplicationModel.DesignMode.DesignModeEnabled)
            {
                return;
            }

            // keep selection and frame in sync
            try { ContentFrame.Navigated += ContentFrame_Navigated; } catch { }
            try { NavList.SelectionChanged += NavList_SelectionChanged; } catch { }

            // navigate to default page
            try { ContentFrame.Navigate(typeof(MainPage)); } catch { }
            try { NavList.SelectedItem = NavHomeItem; } catch { }
        }

        private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var lb = sender as ListBox;
            if (lb?.SelectedItem is ListBoxItem item && item.Tag is string tag)
            {
                NavigateTo(tag);
            }
        }

        private void NavigateTo(string tag)
        {
            try
            {
                Type page = null;
                if (tag == "MainPage") page = typeof(MainPage);
                else if (tag == "Pages.ServerPage" || tag == "ServerPage") page = typeof(Pages.ServerPage);
                else if (tag == "SettingsPage") page = typeof(SettingsPage);

                if (page != null && ContentFrame.CurrentSourcePageType != page)
                {
                    ContentFrame.Navigate(page);
                }
            }
            catch { }
        }

        private void ContentFrame_Navigated(object sender, NavigationEventArgs e)
        {
            try
            {
                var t = e?.SourcePageType;
                if (t == typeof(MainPage)) NavList.SelectedItem = NavHomeItem;
                else if (t == typeof(Pages.ServerPage)) NavList.SelectedItem = NavServerItem;
                else if (t == typeof(SettingsPage)) NavList.SelectedItem = NavSettingsItem;
            }
            catch { }
        }
    }
}
