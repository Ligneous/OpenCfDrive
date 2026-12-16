using System.Text;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Storage;

namespace PreflightPreview;

// A synthetic scope lives only as long as the wizard. No endpoint, path input,
// native converter, service activation or fabricated synced records.
internal sealed class AdoptionSession : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("rehearsal-");
    private readonly List<string> _names = [];
    private readonly string _workId;
    private readonly SqliteMetadataStore _store;
    private readonly IRemoteInventory _catalog;
    private readonly string _scope;
    private readonly string _root;
    private readonly string _rootId;
    private bool _approved;
    private AdoptionPlan? _plan;
    internal NativeSample? Native => _catalog as NativeSample;
    internal int Count => _plan?.Header.Count ?? 0;
    internal int Excluded => _plan?.Excluded ?? 0;

    internal AdoptionSession(Library library, Folder folder)
    {
        _workId = CloudPlaceholderService.RootIdentity(_work.FullName) ?? throw new IOException();
        _root = _work.CreateSubdirectory("sample").FullName;
        _rootId = CloudPlaceholderService.RootIdentity(_root) ?? throw new IOException();
        _scope = $"fixture/{library}/{folder}";
        _catalog = folder switch
        {
            Folder.Native => new NativeSample(),
            Folder.Koofr => new KoofrSample(),
            _ => new Samples.Catalog(folder)
        };
        if (_catalog is NativeSample native) _scope = native.Binding;
        if (_catalog is KoofrSample sample) _scope = sample.Binding;
        _store = new(Path.Combine(_work.FullName, "rehearsal.db"));
        _store.Initialize();
        void Seed(string name, string text)
        {
            using var output = new FileStream(Path.Combine(_root, name), FileMode.CreateNew, FileAccess.Write);
            _names.Add(name);
            output.Write(Encoding.UTF8.GetBytes(text));
        }
        if (folder == Folder.Native)
        {
            foreach (var (name, text) in NativeSample.Payloads()) Seed(name, text);
        }
        else if (folder == Folder.Koofr)
        {
            foreach (var (name, text) in KoofrSample.Payloads()) Seed(name, text);
        }
        else if (folder == Folder.Ready)
        {
            for (int i = 0; i < 130; i++) Seed(Samples.SampleName(i), $"sample-{i}");
        }
        else
        {
            Seed("Guide.txt", "first edition");
            Seed("Draft.txt", library == Library.WorkingCopy ? "new" : "old");
            Seed("Notes.txt", "local");
            Seed("Cover.txt", "unknown");
            Seed("Index.txt", "title");
        }
    }

    internal async Task<PreflightReport> ScanAsync(ReportStore report, IProgress<ScanProgress> progress, CancellationToken token)
    {
        if (SyncRootRegistrar.IsSyncRoot(_root)) throw new IOException();
        var (plan, preview) = await _store.PreviewAdoptionAsync(_root, _scope, _catalog, token, report.Append, progress);
        _plan = plan;
        return preview;
    }

    internal async Task<AdoptionProgress> RehearseAsync(Action<AdoptionProgress> show, CancellationToken token)
    {
        if (_plan is not { } plan || _scope != plan.Header.Scope || plan.RootId != CloudPlaceholderService.RootIdentity(_root) ||
            SyncRootRegistrar.IsSyncRoot(_root)) throw new IOException();
        if (!_approved)
        {
            _store.SaveAdoption(plan, plan.Approval);
            _approved = true;
        }
        var inventory = await _catalog.ListAsync("", token);
        if (!inventory.Complete) throw new IOException();
        var remote = inventory.Items.ToDictionary(i => i.Path, StringComparer.OrdinalIgnoreCase);
        var status = new AdoptionProgress(0, 0, 0, 0, false);
        using var volume = new LocalInventory(_root, null);
        foreach (var entry in _store.ReviewSelection(plan))
        {
            token.ThrowIfCancellationRequested();
            var ok = false;
            try
            {
                var hash = await LocalInventory.HashAsync(_root, new(entry.Path, false, entry.Stamp.Size, entry.Stamp),
                    entry.Digest.Split(':')[0], _ => { }, token);
                ok = volume.Unchanged() && hash == entry.Digest && remote.TryGetValue(entry.Path, out var item) &&
                    item.Path == entry.Path && !item.IsDirectory && item.Size == entry.Stamp.Size &&
                    item.ModifiedTime == entry.Modified && FileVersions.SameHash(hash, item.Hash) == true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            status = new(status.Processed + 1, status.Verified + (ok ? 1 : 0), status.Failed + (ok ? 0 : 1),
                status.VerifiedBytes + (ok ? entry.Stamp.Size : 0), false);
            show(status);
        }
        if (status.Processed != Count || _store.Count() != 0) throw new IOException();
        return status;
    }

    public void Dispose()
    {
        (_catalog as IDisposable)?.Dispose();
        if (CloudPlaceholderService.RootIdentity(_work.FullName) != _workId ||
            CloudPlaceholderService.RootIdentity(_root) != _rootId ||
            File.GetAttributes(_root).HasFlag(FileAttributes.ReparsePoint)) return;
        foreach (var name in _names) File.Delete(Path.Combine(_root, name));
        Directory.Delete(_root, false);
        SqliteMetadataStore.Delete(_store.DbPath);
        File.Delete(_store.DbPath + ".adoption-lock");
        File.Delete(_store.DbPath + ".adoption-owner");
        _work.Delete(false);
    }
}
