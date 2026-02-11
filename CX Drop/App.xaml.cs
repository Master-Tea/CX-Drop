using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer.ShareTarget;
using Windows.Storage;
using CX_Drop.Helpers;

namespace CX_Drop
{
    /// <summary>
    /// 提供特定于应用程序的行为，以补充默认的应用程序类。
    /// </summary>
    sealed partial class App : Application
    {
        /// <summary>
        /// 初始化单一实例应用程序对象。这是执行的创作代码的第一行，
        /// 已执行，逻辑上等同于 main() 或 WinMain()。
        /// </summary>
        public App()
        {
            this.InitializeComponent();
            this.Suspending += OnSuspending;
        }

        /// <summary>
        /// 在应用程序由最终用户正常启动时进行调用。
        /// 将在启动应用程序以打开特定文件等情况下使用。
        /// </summary>
        /// <param name="e">有关启动请求和过程的详细信息。</param>
        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            Frame rootFrame = Window.Current.Content as Frame;

            // 不要在窗口已包含内容时重复应用程序初始化，
            // 只需确保窗口处于活动状态
            if (rootFrame == null)
            {
                // 创建要充当导航上下文的框架，并导航到第一页
                rootFrame = new Frame();

                rootFrame.NavigationFailed += OnNavigationFailed;

                if (e.PreviousExecutionState == ApplicationExecutionState.Terminated)
                {
                    //TODO: 从之前挂起的应用程序加载状态
                }

                // 将框架放在当前窗口中
                Window.Current.Content = rootFrame;
            }

            if (e.PrelaunchActivated == false)
            {
                if (rootFrame.Content == null)
                {
                    // 当导航堆栈尚未还原时，导航到第一页，
                    // 并通过将所需信息作为导航参数传入来配置
                    // 参数
                    rootFrame.Navigate(typeof(MainPage), e.Arguments);
                }
                // 确保当前窗口处于活动状态
                Window.Current.Activate();
            }
        }

        /// <summary>
        /// 当其他应用通过“分享”向本应用发送内容时调用。
        /// 我们将共享的文件复制到应用的临时文件夹，用户可通过主界面的“刷新”看到它们。
        /// </summary>
        /// <param name="args">共享激活参数</param>
        protected override async void OnShareTargetActivated(ShareTargetActivatedEventArgs args)
        {
            var shareOp = args.ShareOperation;
            try
            {
                // If shared data contains storage items (files)
                if (shareOp.Data.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
                {
                    var items = await shareOp.Data.GetStorageItemsAsync();
                    if (items != null && items.Count > 0)
                    {
                        var folder = await FileHelper.GetTempFolderAsync();

                        // get size limit (MB)
                        var local = ApplicationData.Current.LocalSettings;
                        long sizeLimitBytes = 100L * 1024 * 1024;
                        try { if (local.Values.ContainsKey("SizeLimitMB") && long.TryParse(local.Values["SizeLimitMB"]?.ToString(), out var mb)) sizeLimitBytes = Math.Max(0, mb) * 1024 * 1024; } catch { }

                        foreach (var it in items)
                        {
                            if (it is StorageFile sf)
                            {
                                try
                                {
                                    var props = await sf.GetBasicPropertiesAsync();
                                    if (props != null && props.Size > (ulong)sizeLimitBytes && sizeLimitBytes > 0)
                                    {
                                        // skip oversized
                                        continue;
                                    }
                                    await sf.CopyAsync(folder, sf.Name, NameCollisionOption.GenerateUniqueName);
                                }
                                catch
                                {
                                    // ignore individual file errors
                                }
                            }
                        }
                    }
                }
                else
                {
                    // nothing we can handle; just complete
                }

                // Ensure app window is shown and navigated to MainPage so user can press Refresh
                await Windows.ApplicationModel.Core.CoreApplication.MainView.CoreWindow.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    Frame rootFrame = Window.Current.Content as Frame;
                    if (rootFrame == null)
                    {
                        rootFrame = new Frame();
                        rootFrame.NavigationFailed += OnNavigationFailed;
                        Window.Current.Content = rootFrame;
                    }

                    // Navigate to MainPage (or existing) and activate window
                    try { rootFrame.Navigate(typeof(MainPage)); } catch { }
                    Window.Current.Activate();
                });

                try { shareOp.ReportCompleted(); } catch { try { shareOp.DismissUI(); } catch { } }
            }
            catch
            {
                try { shareOp.ReportCompleted(); } catch { }
            }
        }

        /// <summary>
        /// 导航到特定页失败时调用
        /// </summary>
        ///<param name="sender">导航失败的框架</param>
        ///<param name="e">有关导航失败的详细信息。</param>
        void OnNavigationFailed(object sender, NavigationFailedEventArgs e)
        {
            throw new Exception("Failed to load Page " + e.SourcePageType.FullName);
        }

        /// <summary>
        /// 在将要挂起应用程序执行时调用。  在不知道应用程序
        /// 无需知道应用程序会被终止还是会恢复，
        /// 并让内存内容保持不变。
        /// </summary>
        /// <param name="sender">挂起的请求的源。</param>
        /// <param name="e">有关挂起请求的详细信息。</param>
        private void OnSuspending(object sender, SuspendingEventArgs e)
        {
            var deferral = e.SuspendingOperation.GetDeferral();
            //TODO: 保存应用程序状态并停止任何后台活动
            deferral.Complete();
        }
    }
}
