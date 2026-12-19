using System;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace CX_Drop.Helpers
{
    // One pending file offer per view. Activating the toast only foregrounds
    // the existing prompt, never accepts an offer or starts a new session.
    internal sealed class IncomingShareToast
    {
        internal const string Launch = "cxdrop-incoming";
        private const string Tag = "file-offer";
        private const string Group = "quick-share";
        private ToastNotification pending;

        internal void Show(string summary, DateTimeOffset expires)
        {
            Dismiss();
            if (expires <= DateTimeOffset.Now) return;
            try
            {
                var xml = new XmlDocument();
                xml.LoadXml($"<toast launch='{Launch}'><visual><binding template='ToastGeneric'>" +
                    "<text>快速分享 · 收到文件请求</text><text/><text>点击查看并确认是否接收。</text>" +
                    "</binding></visual></toast>");
                // Remote device names are text, not XML. Keep PINs, paths and file names in the app.
                xml.GetElementsByTagName("text")[1].InnerText = summary;
                var toast = new ToastNotification(xml) { Tag = Tag, Group = Group, ExpirationTime = expires };
                ToastNotificationManager.CreateToastNotifier().Show(toast);
                pending = toast;
            }
            catch (Exception) { /* The in-app prompt still works when notifications are unavailable. */ }
        }

        internal void Dismiss()
        {
            var toast = pending;
            if (toast == null) return;
            pending = null;
            try { ToastNotificationManager.CreateToastNotifier().Hide(toast); } catch (Exception) { }
            try { ToastNotificationManager.History.Remove(Tag, Group); } catch (Exception) { }
        }
    }
}
