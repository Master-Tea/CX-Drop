using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using CX_Drop.Helpers;

internal static partial class NearbySmoke
{
    private static async Task TestPendingQueue(StorageFolder web, StorageFolder other, StorageFile second)
    {
        var queue = new CX_Drop.Nearby.PendingFileQueue();
        var reopened = await other.GetFileAsync(second.Name);
        Check(queue.TrySelect(new[] { files[0], second }, false) && queue.TrySelect(new[] { reopened, files[1] }, true), "Queue append failed");
        Check(queue.Files.Count == 3 && queue.Files[0].IsEqual(files[0]) && queue.Files[1].IsEqual(second) && queue.Files[2].IsEqual(files[1]),
            "Queue lost distinct same-name files or duplicated a reopened file");
        var download = new CX_Drop.Nearby.DirectExchange(queue.ForBrowser(false), 0, staging, web);
        var upload = new CX_Drop.Nearby.DirectExchange(queue.ForBrowser(true), 0, staging, web);
        Check(upload.Files.Count == 0 && queue.Files.Count == 3, "Receive-only page exposed or cleared the pending files");
        var isolated = new CX_Drop.Nearby.PendingFileQueue();
        isolated.TrySelect(new[] { files[1] }, false);
        Check(queue.Files.Count == 3 && isolated.Files.Count == 1, "A separate share target modified the main window queue");
        queue.TrySelect(new StorageFile[0], false);
        Check(queue.Files.Count == 0 && download.Files.Count == 3, "Clearing the queue mutated a previous snapshot");
        Console.WriteLine("PASS pending queue: append, duplicate handles, same-name files, receive-only isolation, clear and share target isolation");
    }

    private static async Task TestShareTarget(StorageFolder root)
    {
        Check(!ShareFiles.TakeServerRequest(null) && !ShareFiles.TakeServerRequest(new Uri("files", UriKind.Relative)),
            "Incomplete activation should not start the server");
        var web = await root.CreateFolderAsync("http-share");
        var other = await root.CreateFolderAsync("other-sender");
        var second = await other.CreateFileAsync(files[0].Name);
        File.WriteAllText(second.Path, "different");
        await TestPendingQueue(web, other, second);
        var package = new DataPackage();
        package.SetStorageItems(new IStorageItem[] {files[0], second, files[1]}, true);
        var data = package.GetView();
        var incoming = await Task.Run(() => ShareFiles.ReadAsync(data));
        Check(incoming[0].Path == files[0].Path && incoming[1].Path == second.Path && incoming[2].Path == files[1].Path &&
            !Directory.EnumerateFileSystemEntries(web.Path).Any(), "Quick should use only the original handles and never publish them");
        var text = new DataPackage();
        text.SetText("unsupported");
        try { await ShareFiles.ReadAsync(text.GetView()); throw new Exception("Accepted a text-only share"); }
        catch (InvalidDataException) { }
        foreach (var bad in new[] {new IStorageItem[0], new IStorageItem[] {files[0], other}})
        {
            try { ShareFiles.FromStorageItems(bad); throw new Exception("Accepted a folder or empty share"); }
            catch (InvalidDataException) { }
        }
        Console.WriteLine("PASS share target: read WinRT file package on worker, preserve original handles, reject text, folders and empty shares");
        try
        {
            await ShareFiles.ImportHttpAsync(incoming, staging, web, 1, i => { }, CancellationToken.None);
            throw new Exception("Oversized share was published");
        }
        catch (InvalidDataException) { }
        Check(!Directory.EnumerateFileSystemEntries(web.Path).Any(), "Size check leaked files");
        Console.WriteLine("PASS share target: HTTP size limit rejects the whole batch before publication");
        using (var stop = new CancellationTokenSource())
        {
            try
            {
                await ShareFiles.ImportHttpAsync(incoming, staging, web, 0, i => { if (i == 2) stop.Cancel(); }, stop.Token);
                throw new Exception("Cancelled operation completed");
            }
            catch (OperationCanceledException) { }
        }
        Check(!Directory.EnumerateFileSystemEntries(web.Path).Any() && !Directory.EnumerateFileSystemEntries(staging.Path).Any(), "Cancelled import leaked files");
        Console.WriteLine("PASS share target: cancel during second file and clean staging");
        var original = await web.CreateFileAsync(files[0].Name);
        File.WriteAllText(original.Path, "existing");
        var saved = await ShareFiles.ImportHttpAsync(incoming, staging, web, 0, i => { }, CancellationToken.None);
        Check(saved.Count == 3 && Directory.GetFiles(web.Path).Length == 4 && File.ReadAllText(original.Path) == "existing" &&
            File.ReadAllBytes(saved[0].Path).SequenceEqual(bytes) && File.ReadAllText(saved[1].Path) == "different" && new FileInfo(saved[2].Path).Length == 0 &&
            File.ReadAllBytes(files[0].Path).SequenceEqual(bytes) && File.ReadAllText(second.Path) == "different" && !Directory.EnumerateFileSystemEntries(staging.Path).Any(),
            "HTTP import lost or overwrote files");
        Console.WriteLine("PASS share target: HTTP import, duplicate Unicode names, empty file, preserve originals");
    }
}
