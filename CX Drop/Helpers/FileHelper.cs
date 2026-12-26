using System;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.AccessCache;

namespace CX_Drop.Helpers
{
    public static class FileHelper
    {
        private const string TempFolderTokenKey = "TempFolderToken";

        private static string FolderToken(ApplicationDataContainer settings) =>
            settings.Values.TryGetValue(TempFolderTokenKey, out var token) ? token as string : null;

        public static long GetSizeLimitBytes()
        {
            const long bytesPerMb = 1024L * 1024;
            long mb;
            if (!ApplicationData.Current.LocalSettings.Values.TryGetValue("SizeLimitMB", out var value) ||
                !long.TryParse(value?.ToString(), out mb)) mb = 100;
            return Math.Max(0, Math.Min(mb, long.MaxValue / bytesPerMb)) * bytesPerMb;
        }

        public static async Task<StorageFolder> GetTempFolderAsync()
        {
            var settings = ApplicationData.Current.LocalSettings;
            var token = FolderToken(settings);
            if (!string.IsNullOrEmpty(token))
            {
                try
                {
                    return await StorageApplicationPermissions.FutureAccessList.GetFolderAsync(token);
                }
                catch
                {
                    // A second view can have selected a different folder while
                    // this access request was pending.
                    if (FolderToken(settings) == token) settings.Values.Remove(TempFolderTokenKey);
                    try
                    {
                        if (StorageApplicationPermissions.FutureAccessList.ContainsItem(token))
                            StorageApplicationPermissions.FutureAccessList.Remove(token);
                    }
                    catch (Exception) { /* The entry is already inaccessible. */ }
                }
            }

            return await GetDefaultTempFolderAsync();
        }

        public static async Task SetTempFolderAsync(StorageFolder newFolder)
        {
            if (newFolder == null)
                throw new ArgumentNullException(nameof(newFolder));

            var settings = ApplicationData.Current.LocalSettings;
            var previousToken = FolderToken(settings);
            var previousFolder = await GetTempFolderAsync();
            if (string.Equals(previousFolder.Path, newFolder.Path, StringComparison.OrdinalIgnoreCase))
                return;

            var newToken = StorageApplicationPermissions.FutureAccessList.Add(newFolder);
            try
            {
                await MoveFilesAsync(previousFolder, newFolder);
                settings.Values[TempFolderTokenKey] = newToken;

                if (!string.IsNullOrEmpty(previousToken) && StorageApplicationPermissions.FutureAccessList.ContainsItem(previousToken))
                    StorageApplicationPermissions.FutureAccessList.Remove(previousToken);
            }
            catch
            {
                if (StorageApplicationPermissions.FutureAccessList.ContainsItem(newToken))
                    StorageApplicationPermissions.FutureAccessList.Remove(newToken);
                throw;
            }
        }

        public static async Task RestoreDefaultTempFolderAsync()
        {
            var settings = ApplicationData.Current.LocalSettings;
            var previousToken = FolderToken(settings);
            if (string.IsNullOrEmpty(previousToken))
                return;

            var previousFolder = await GetTempFolderAsync();
            var defaultFolder = await GetDefaultTempFolderAsync();
            await MoveFilesAsync(previousFolder, defaultFolder);

            settings.Values.Remove(TempFolderTokenKey);
            if (StorageApplicationPermissions.FutureAccessList.ContainsItem(previousToken))
                StorageApplicationPermissions.FutureAccessList.Remove(previousToken);
        }

        public static async Task ClearTempFolderAsync()
        {
            var folder = await GetTempFolderAsync();
            var files = await folder.GetFilesAsync();
            foreach (var file in files)
            {
                await file.DeleteAsync();
            }
            // Also discard pending resumable-upload data.
            try
            {
                var uploads = await folder.GetFolderAsync(".cxdrop-uploads");
                var pending = await uploads.GetFilesAsync();
                foreach (var p in pending)
                {
                    await p.DeleteAsync();
                }
            }
            catch { }
        }

        private static async Task<StorageFolder> GetDefaultTempFolderAsync()
        {
            return await ApplicationData.Current.LocalFolder.CreateFolderAsync("CX Drop", CreationCollisionOption.OpenIfExists);
        }

        private static async Task MoveFilesAsync(StorageFolder source, StorageFolder destination)
        {
            if (string.Equals(source.Path, destination.Path, StringComparison.OrdinalIgnoreCase))
                return;

            var files = await source.GetFilesAsync();
            foreach (var file in files)
            {
                await file.CopyAsync(destination, file.Name, NameCollisionOption.GenerateUniqueName);
                await file.DeleteAsync();
            }
        }
    }
}
