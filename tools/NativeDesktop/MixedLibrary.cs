using System.Drawing.Imaging;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.App;

// Closed, generated inventory. Its immutable revision does not model a live provider.
// No caller-supplied paths, client credentials or existing sync roots.
internal sealed class MixedLibrary : IRevisionInventory
{
    internal string Work { get; }
    internal MixedLibrary(string work, string revision)
    {
        Work = work;
        Revision = revision;
    }
    internal string Root => Path.Combine(Work, "Local");
    internal string Peer => Path.Combine(Work, "Cloud");
    internal string Journal => Path.Combine(Work, "selection.db");
    internal const string Scope = "native:closed-selection";
    public string Revision { get; } = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string,List<CloudItem>> _tree = new(StringComparer.Ordinal) { [""] = [] };
    internal readonly Dictionary<string,byte[]> Originals = new(StringComparer.Ordinal);
    public Task<InventoryListing> ListAsync(string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(new InventoryListing(_tree[directory].ToArray(), true));
    }

    internal MixedLibrary(int count, CancellationToken token)
    {
        if (count is < 1 or > 2000) throw new ArgumentOutOfRangeException(nameof(count));
        Work = Directory.CreateTempSubdirectory("ocfd-selection-").FullName;
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Peer);
        void Save(string side, string key, byte[] bytes)
        {
            using var file = new FileStream(Path.Combine(side,key),FileMode.CreateNew,FileAccess.Write);
            file.Write(bytes);
        }
        void Folder(string key)
        {
            if (_tree.ContainsKey(key)) return;
            var index = key.LastIndexOf('/');
            string parent = index < 0 ? "" : key[..index];
            Folder(parent);
            _tree[parent].Add(new CloudItem { Path=key, Name=key[(index+1)..], IsDirectory=true });
            _tree.Add(key, []);
            foreach (var side in new[]{Root,Peer}) Directory.CreateDirectory(Path.Combine(side,key));
        }
        void Pair(string key, byte[]? local, byte[]? remote, string? spelling = null, bool digest = true)
        {
            token.ThrowIfCancellationRequested();
            int slash = key.LastIndexOf('/');
            string parent = slash < 0 ? "" : key[..slash];
            Folder(parent);
            if (local != null)
            {
                Save(Root,key,local);
                Originals.Add(key,SHA256.HashData(local));
            }
            if (remote == null) return;
            key = spelling ?? key;
            Save(Peer,key,remote);
            _tree[parent].Add(new CloudItem { Path=key, Name=key[(slash+1)..], Size=remote.Length,
                Hash=digest ? "sha256:"+Convert.ToHexStringLower(SHA256.HashData(remote)) : null,
                ModifiedTime=DateTimeOffset.FromUnixTimeMilliseconds(1700000000000) });
        }
        void Same(string key, byte[] data) => Pair(key,data,data);
        Folder("Archive/Empty");
        Same("Archive/empty.txt",[]);
        Same("Notes/\u8ba1\u5212.md","# Plans\n"u8.ToArray());
        Same("Notes/caf\u00e9.txt","draft"u8.ToArray());
        Same("Notes/"+new string('x',108)+".txt","long name"u8.ToArray());
        Same("Office/report.docx",Archive(true));
        Same("Office/report.pdf",Pdf());
        Same("Archive/source.zip",Archive(false));
        foreach(var (ext,codec) in new[]{("png",ImageFormat.Png),("jpg",ImageFormat.Jpeg),("bmp",ImageFormat.Bmp)})
        {
            using var image = new Bitmap(64,40);
            using var data = new MemoryStream();
            using (var g = Graphics.FromImage(image)) g.Clear(Color.Teal);
            image.Save(data,codec);
            Same("Photos/view."+ext,data.ToArray());
        }
        foreach(int n in new[]{8192,1048576,4194304})
        {
            using var buffer = new MemoryStream();
            using var w = new BinaryWriter(buffer);
            w.Write("RIFF"u8); w.Write(n+36); w.Write("WAVEfmt "u8); w.Write(16);
            w.Write((short)1); w.Write((short)1); w.Write(16000); w.Write(32000);
            w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(n); w.Write(new byte[n]);
            Same($"Media/silence-{n}.wav",buffer.ToArray());
        }
        for (int i=0;i<count;i++)
            Same($"Projects/2026/Week/Working/Notes/{i:D5}.txt",Encoding.UTF8.GetBytes($"Revision {i}"));
        Pair("Review/local.txt",[1],null);
        Pair("Review/remote.txt",null,[2]);
        Pair("Review/different.txt",[65],[66]);
        Pair("Review/missing.txt",[1],[1],digest:false);
        Pair("Review/case.txt",[1],[1],"Review/CASE.txt");
        Pair("Review/\u00e9.txt",[1],[1],"Review/e\u0301.txt");
    }

#if PORTABLE_CFAPI && !LIVE_LAB
    // Pair files can reopen unopened synthetic workspaces only. Approval
    // and recovery use distinct records and never come from this inventory.
    private sealed record Pair(string Work, string Local, string Remote, string Revision,
        Dictionary<string,List<CloudItem>> Items);
    private static readonly byte[] Entropy = "OpenCfDrive.MixedPair.31"u8.ToArray();

    internal void SavePair()
    {
        var pair = new Pair(Work, Id(Root), Id(Peer), Revision, _tree);
        using var file = new FileStream(Path.Combine(Work,"inventory.pair"),FileMode.CreateNew,FileAccess.Write,FileShare.None);
        file.Write(ProtectedData.Protect(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(pair),
            Entropy, DataProtectionScope.CurrentUser));
        file.Flush(true);
    }

    private static string Id(string path) =>
        OpenCfDrive.Core.CloudFiles.CloudPlaceholderService.RootIdentity(path) ?? throw new IOException();

    internal static MixedLibrary SelectPair(string folder)
    {
        var work = Path.GetFullPath(folder);
        if (Path.GetDirectoryName(work)!=Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
            !Path.GetFileName(work).StartsWith("ocfd-selection-",StringComparison.Ordinal)) throw new IOException();
        using var parent = new LocalInventory(work,null);
        var file = Path.Combine(work,"inventory.pair");
        using var meta = LocalInventory.Open(file,false);
        if (LocalInventory.Inspect(meta,false).Size is <=0 or >1048576) throw new IOException();
        var data = ProtectedData.Unprotect(File.ReadAllBytes(file),Entropy,DataProtectionScope.CurrentUser);
        var pair = System.Text.Json.JsonSerializer.Deserialize<Pair>(data) ?? throw new IOException();
        var library = new MixedLibrary(work,pair.Revision);
        if (work!=pair.Work || Id(library.Root)!=pair.Local || Id(library.Peer)!=pair.Remote ||
            File.Exists(library.Journal) || File.Exists(Path.Combine(work,"resume.selection"))) throw new IOException();
        using var local = new LocalInventory(library.Root,null);
        using var cloud = new LocalInventory(library.Peer,null);
        library._tree.Clear();
        foreach (var (key,items) in pair.Items) library._tree.Add(key,items);
        return library;
    }
#endif

    private static byte[] Archive(bool office)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output,ZipArchiveMode.Create,true))
        {
            void Add(string path,string text)
            {
                using var data = zip.CreateEntry(path).Open();
                data.Write(Encoding.UTF8.GetBytes(text));
            }
            if (office)
            {
                Add("[Content_Types].xml","""<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>""");
                Add("_rels/.rels","""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>""");
                Add("word/document.xml","""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Example</w:t></w:r></w:p></w:body></w:document>""");
            }
            else Add("source/notes.txt","Archive example");
        }
        return output.ToArray();
    }

    private static byte[] Pdf()
    {
        var text = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        foreach(var obj in new[]{"<< /Type /Catalog /Pages 2 0 R >>","<< /Type /Pages /Count 1 /Kids [3 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /Resources << >> /MediaBox [0 0 150 150] >>"})
        {
            offsets.Add(text.Length);
            text.Append($"{offsets.Count} 0 obj\n{obj}\nendobj\n");
        }
        int start=text.Length;
        text.Append("xref\n0 4\n0000000000 65535 f \n");
        foreach(int pos in offsets) text.Append($"{pos:D10} 00000 n \n");
        text.Append($"trailer\n<< /Root 1 0 R /Size 4 >>\nstartxref\n{start}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(text.ToString());
    }
}
