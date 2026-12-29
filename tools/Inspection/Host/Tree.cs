#if MANAGED
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class Tree
{
    internal static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException();
    }

    internal static void Unique(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in node.EnumerateObject())
            {
                Require(names.Add(f.Name));
                Unique(f.Value);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var c in node.EnumerateArray()) Unique(c);
    }

    internal static bool Valid(string name) => name.Length is >0 and <=255 &&
        name is not "." and not ".." && name.IndexOfAny(['/', '\\','%','#','?']) < 0 &&
        !name.Any(char.IsControl) && name[^1] is not (' ' or '.');

    internal static Member Row(JsonElement row, string parent, string root)
    {
        var name = row.GetProperty("name").GetString()!;
        Require(Valid(name));
        string key = parent.Length == 0 ? name : parent + "/" + name;
        Require(Encoding.UTF8.GetByteCount(key) < 8000);
        if (row.TryGetProperty("path",out var returned)) Require(returned.GetString() == root + "/" + key);
        var type = row.GetProperty("type").GetString();
        Require(type is "dir" or "file");
        if (type == "dir") return new(key,true,0,0,"",false);
        long size = row.GetProperty("size").GetInt64();
        Require(size >= 0);
        long ms = row.TryGetProperty("modified",out var date) ? date.GetInt64() : 0;
        string md5 = row.TryGetProperty("hash",out var digest) ? digest.GetString() ?? "" : "";
        bool uncertain = md5.Length != 32 || !md5.All(char.IsAsciiHexDigit) ||
            ms is < 1000000000000 || ms > DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds();
        return new(key,false,size,ms,uncertain ? "" : md5.ToLowerInvariant(),uncertain);
    }

    // A cursor is never a snapshot. On a new authorization replay the prefix
    // from page zero and verify its chain before accepting any continuation.
    internal static async Task<int> Walk(string root, Func<string,int,Task<byte[]>> get,
        Func<Member,Task> emit, Action<int,string> checkpoint, CancellationToken stop, bool paged = false)
    {
        byte[] chain = SHA256.HashData(Encoding.UTF8.GetBytes(root));
        int total = 0, pages = 0;
        async Task Visit(string parent,int depth)
        {
            Require(depth <= 128);
            var dirs = new List<string>();
            for (int page=0;;page++)
            {
                stop.ThrowIfCancellationRequested();
                Require(++pages <= 100000);
                var raw = await get(parent,page);
                Require(raw.Length is >0 and <=16777216);
                using var doc = JsonDocument.Parse(raw,new JsonDocumentOptions { MaxDepth=16 });
                var obj = doc.RootElement;
                Unique(obj);
                Require(obj.EnumerateObject().Count() == (paged ? 2 : 1));
                var rows = obj.GetProperty("files");
                Require(rows.GetArrayLength() <= 100000);
                foreach (var row in rows.EnumerateArray())
                {
                    stop.ThrowIfCancellationRequested();
                    Require(++total <= 2000000);
                    var m = Row(row,parent,root);
                    if (m.Dir)
                    {
                        Require(dirs.Count < 10000);
                        dirs.Add(m.Path);
                    }
                    await emit(m);
                }
                chain = SHA256.HashData([..chain,..SHA256.HashData(Encoding.UTF8.GetBytes(parent)),..SHA256.HashData(raw)]);
                checkpoint(pages,Convert.ToHexString(chain));
                if (!paged || obj.GetProperty("next").ValueKind == JsonValueKind.Null) break;
                Require(obj.GetProperty("next").GetInt32() == page+1 && rows.GetArrayLength() > 0);
            }
            // Never reinterpret normalization aliases as the same child.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in dirs) Require(names.Add(dir.Normalize()));
            foreach (string dir in dirs) await Visit(dir,depth+1);
        }
        await Visit("",0);
        return total;
    }
}
#endif
