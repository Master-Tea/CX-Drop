using System.Collections.Generic;
using System.Linq;
using Windows.Storage;

namespace CX_Drop.Nearby
{
    // Owned by the main window, not the navigation page. Preserve picker access
    // with the original handles; never publish them or persist their paths.
    internal sealed class PendingFileQueue
    {
        internal IReadOnlyList<StorageFile> Files { get; private set; } = new StorageFile[0];

        internal bool TrySelect(IReadOnlyList<StorageFile> files, bool append)
        {
            if (!append)
            {
                if (files.Count > NearbyProtocol.MaxFiles) return false;
                Files = files.ToArray();
                return true;
            }
            var next = Files.ToList();
            foreach (var file in files)
            {
                if (next.Any(existing => existing.IsEqual(file))) continue;
                if (next.Count == NearbyProtocol.MaxFiles) return false;
                next.Add(file);
            }
            Files = next.ToArray();
            return true;
        }

        // A receive-only browser session must never expose a previous selection.
        internal IReadOnlyList<StorageFile> ForBrowser(bool receiving) => receiving ? new StorageFile[0] : Files;
    }
}
