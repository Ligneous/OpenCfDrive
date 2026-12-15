using System.Security.Cryptography;
using System.Text;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;

namespace PreflightPreview;

internal enum Library { WorkingCopy, Archive }
internal enum Folder { Documents, MissingPage, LargeCatalog, Observed, Ready }

/// <summary>The preview accepts only fixture IDs. Neither paths nor endpoints come from the UI.</summary>
internal static class Samples
{
    public static async Task<PreflightReport> ScanAsync(Library library, Folder folder,
        IProgress<ScanProgress>? progress, CancellationToken token, Action<PreflightRow>? append = null)
    {
        if (!Enum.IsDefined(library) || !Enum.IsDefined(folder)) throw new ArgumentOutOfRangeException();
        var root = Directory.CreateTempSubdirectory("inventory-sample-");
        var files = new List<string>();
        void Add(string name, string text)
        {
            var path = Path.Combine(root.FullName, name);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            files.Add(path);
            stream.Write(Encoding.UTF8.GetBytes(text));
        }

        try
        {
            Add("Guide.txt", "first edition");
            Add("Draft.txt", library == Library.WorkingCopy ? "new" : "old");
            Add("Notes.txt", "local");
            Add("Cover.txt", "unknown");
            Add("Index.txt", "title");
            return await MigrationPreflight.ScanAsync(root.FullName, new Catalog(folder),
                onRow: append, progress: progress, cancellationToken: token).ConfigureAwait(false);
        }
        finally
        {
            // Never walk the tree during cleanup. Leave unexpected entries alone.
            root.Refresh();
            if (root.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
            foreach (var path in files) File.Delete(path);
            root.Delete(recursive: false);
        }
    }

    internal static string SampleName(int i) =>
        i == 0 ? new string('a', 168) + "-résumé.txt" : $"Sample-{i:D3}.txt";

    internal sealed class Catalog(Folder folder) : IRemoteInventory
    {
        private static CloudItem Item(string name, string text, bool digest = true)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            return new CloudItem
            {
                Name = name, Path = name, Size = bytes.Length,
                Hash = digest ? "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)) : null
            };
        }

        public Task<InventoryListing> ListAsync(string directory, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (directory == "")
            {
                if (folder == Folder.Ready)
                    return Task.FromResult(new InventoryListing(Enumerable.Range(0, 130)
                        .Select(i => Item(SampleName(i), $"sample-{i}")).ToArray(), true));
                var items = new List<CloudItem>
                {
                    Item("Guide.txt", "first edition"), Item("Draft.txt", "old"),
                    Item("Cover.txt", "unknown", false), Item("index.txt", "title"),
                    Item("Schedule.txt", "remote")
                };
                if (folder == Folder.Observed)
                    return Task.FromResult(new InventoryListing(items, false, ObservationOnly: true, TrustedObservations: true));
                if (folder != Folder.Documents)
                {
                    var count = folder == Folder.LargeCatalog ? 100 : 1;
                    for (var i = 0; i < count; i++)
                    {
                        var name = $"Collection-{i:D3}";
                        items.Add(new CloudItem { Name = name, Path = name, IsDirectory = true });
                    }
                }
                return Task.FromResult(new InventoryListing(items, true));
            }
            if (folder != Folder.LargeCatalog)
                return Task.FromResult(new InventoryListing([], false));

            var entries = new CloudItem[1000];
            for (var i = 0; i < entries.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var name = $"Record-{i:D4}.txt";
                entries[i] = new CloudItem { Name = name, Path = directory + "/" + name, Size = 140 };
            }
            return Task.FromResult(new InventoryListing(entries, true));
        }
    }
}
