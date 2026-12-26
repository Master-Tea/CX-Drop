using System;
using Windows.ApplicationModel.Activation;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using CX_Drop.Pages;

namespace CX_Drop
{
    sealed partial class App : Application
    {
        public App() => InitializeComponent();

        internal static bool StartOnQuickShare
        {
            get
            {
                try { return ApplicationData.Current.LocalSettings.Values.TryGetValue("StartupPage", out var page) && page as string == "QuickShare"; }
                catch (Exception) { return false; }
            }
            set => ApplicationData.Current.LocalSettings.Values["StartupPage"] = value ? "QuickShare" : "Http";
        }

        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            if (!e.PrelaunchActivated) OpenShell(useStartupPage: true);
        }

        private static void OpenShell(bool useStartupPage = false)
        {
            var window = Window.Current;
            var root = window.Content as Frame;
            if (root == null)
            {
                root = new Frame();
                window.Content = root;
            }
            if (root.Content == null) root.Navigate(typeof(AppShell), useStartupPage && StartOnQuickShare);
            window.Activate();
        }

        protected override async void OnActivated(IActivatedEventArgs args)
        {
            if (args is ToastNotificationActivatedEventArgs toast && toast.Argument == Helpers.IncomingShareToast.Launch)
            {
                // Reuse the live view: navigating again would disconnect the sender.
                OpenShell();
                AppShell.Current?.RevealIncomingShare();
                return;
            }
            if (args is ProtocolActivatedEventArgs protocol)
            {
                var uri = protocol.Uri;
                bool start = Helpers.ShareFiles.TakeServerRequest(uri);
                if (!start && uri?.OriginalString != "cxdrop-web:files") return;
                OpenShell();
                var shell = AppShell.Current;
                if (shell == null) return;
                if (start) await shell.ServeSharedFilesAsync();
                else shell.ShowHttp();
                return;
            }
            base.OnActivated(args);
        }

        protected override void OnShareTargetActivated(ShareTargetActivatedEventArgs args)
        {
            // A ShareTarget activation owns its own view and dispatcher. Do not
            // replace the frame, scheduler or selection in the normal app view.
            try
            {
                Window.Current.Content = new ShareTargetPage(args.ShareOperation);
                Window.Current.Activate();
            }
            catch
            {
                try { args.ShareOperation.ReportError("无法打开 CX Drop 分享窗口，请重新分享。"); } catch { }
            }
        }
    }
}
