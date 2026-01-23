using System;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.ApplicationModel;

namespace CX_Drop.Helpers
{
    public static class FileHelper
    {
        public static async Task<StorageFolder> GetTempFolderAsync()
        {
            var baseFolder = ApplicationData.Current.LocalFolder;
            var folder = await baseFolder.CreateFolderAsync("CX Drop", CreationCollisionOption.OpenIfExists);
            return folder;
        }
        public static async Task ClearTempFolderAsync()
        {
            var folder = await GetTempFolderAsync();
            var files = await folder.GetFilesAsync();
            foreach (var file in files)
            {
                await file.DeleteAsync();
            }
        }
    }
}