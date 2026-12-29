#if MANAGED
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Tree;

internal sealed record Grant(string Binding, long Until, int Limit, int Remaining, string Account, string Email,
    string Mount, string Root, string[] Addresses, string[] Restricted, string Anchor,
    string? ApprovedRoot = null, int ListingSlots = 1);

internal static class Metadata
{
    private const string Endpoint = "app.koofr.net";
    internal static async Task<Receipt> Scan(Scope scope, Action check, Func<Member,Task> emit, CancellationToken token)
    {
        var vault = Path.Combine(Scope.Home,"Vault");
        var policy = Path.Combine(vault,"grant.json");
        var bytes = File.ReadAllBytes(policy);
        Require(Convert.ToHexString(SHA256.HashData(bytes)) == scope.GrantHash);
        var g = JsonSerializer.Deserialize<Grant>(bytes)!;
        // The sealed policy chooses a subtree. The Reader cannot supply a parent,
        // alter the target or buy larger responses with unreserved bytes.
        var anchor = g.ApprovedRoot;
        bool authorized = anchor == null
            ? g.Root[1..].Split('/') is [_, "library23", _, ..]
            : anchor.StartsWith("/ocfd-lab-",StringComparison.Ordinal) && anchor[1..].Split('/') is [_, _, ..] &&
              anchor[1..].Split('/').All(Valid) &&
              (g.Root == anchor || g.Root.StartsWith(anchor + "/",StringComparison.Ordinal));
        Require(g.Binding == scope.Binding && g.Until == scope.Until && g.Limit == scope.Limit &&
            g.Remaining is >=500 and <=10240 && g.Anchor.Length == 64 && g.Account.Length == 64 &&
            g.Mount.Length is >0 and <=128 && g.Mount.All(c=>char.IsAsciiLetterOrDigit(c) || c is '_' or '-') &&
            g.Root.StartsWith("/ocfd-lab-",StringComparison.Ordinal) &&
            authorized && g.Root[1..].Split('/').All(Valid) && g.ListingSlots is >=1 and <=64 &&
            g.Email.IndexOfAny([':', '\r', '\n']) < 0 && g.Addresses.Length is >0 and <=16);
        string state = Path.Combine(Scope.Home,"Private",g.Binding);
        Directory.CreateDirectory(state);
        string secret = Path.Combine(vault,"secret");
        string secretHash = Scope.Hash(secret);
        byte[] password = Envelope.Open(File.ReadAllBytes(secret));
        try
        {
            Require(password.Length is >=8 and <=512);
            using var http = new HttpClient(scope.Fixture ? new Synthetic(g) : Handler(g),
                disposeHandler:true) { Timeout=TimeSpan.FromSeconds(25) };
            string prefix = "/api/v2/mounts/" + g.Mount;
            int calls = 0, reserved = 0;
            async Task<byte[]> Get(string route, string? key = null)
            {
                string uri = route switch
                {
                    "identity" => "/api/v2/user",
                    "mounts" => "/api/v2/mounts",
                    "detail" => prefix,
                    "shared" => "/api/v2/shared",
                    "list" or "info" when key != null && (key == g.Root || key.StartsWith(g.Root+"/",StringComparison.Ordinal)) &&
                        key[1..].Split('/').All(Valid) => prefix+"/files/"+route+"?path="+Uri.EscapeDataString(key).Replace("%20","+"),
                    _ => throw new UnauthorizedAccessException()
                };
                using var request = new HttpRequestMessage(HttpMethod.Get,"https://"+Endpoint+uri);
                Require(request.RequestUri!.PathAndQuery == uri);
                // One new HTTP/1.1 connection per prepaid slot. Never let an
                // idle pooled socket retry on another connection.
                request.Headers.ConnectionClose = true;
                request.Headers.AcceptEncoding.ParseAdd("identity");
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.UserAgent.ParseAdd("go koofrclient");
                byte[] basic = [..Encoding.UTF8.GetBytes(g.Email+":"),..password];
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic",Convert.ToBase64String(basic));
                CryptographicOperations.ZeroMemory(basic);
                int slots = route == "list" ? g.ListingSlots : 1;
                Require(reserved <= g.Limit - slots);
                reserved += slots;
                calls++;
                int ceiling = slots * 16384;
                check();
                string stem = Path.Combine(state,calls.ToString("D4"));
                void Audit(string kind,object row) => InspectionService.WriteOnce(stem+kind,JsonSerializer.SerializeToUtf8Bytes(row));
                Audit(".reserved",new {route,slots,reserved,utc=DateTimeOffset.UtcNow});
                Require(Scope.Hash(secret)==secretHash && Scope.Hash(policy)==scope.GrantHash);
                check();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(25));
                using var response = await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
                Audit(".status",new {status=(int)response.StatusCode});
                var h = response.Content.Headers;
                Require(response.StatusCode == HttpStatusCode.OK && h.ContentType?.MediaType == "application/json" &&
                    (h.ContentLength == null || h.ContentLength < ceiling) && h.ContentRange == null && h.ContentEncoding.Count == 0 &&
                    !new[]{"Location","Link","Trailer","Content-Range","Content-Encoding"}.Any(k=>response.Headers.NonValidated.Contains(k)||h.NonValidated.Contains(k)));
                var buffer = new byte[ceiling];
                using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                int n = await stream.ReadAtLeastAsync(buffer,buffer.Length,false,deadline.Token);
                Require(n < buffer.Length && (h.ContentLength==null || h.ContentLength==n) && !response.TrailingHeaders.Any());
                Audit(".received",new {n});
                check();
                return buffer[..n];
            }
            async Task<JsonElement> Read(string route,string? key=null)
            {
                using var json = JsonDocument.Parse(await Get(route,key));
                Unique(json.RootElement);
                return json.RootElement.Clone();
            }
            async Task Identity()
            {
                var user = await Read("identity");
                string id = user.GetProperty("id").GetString()!;
                Require(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))==g.Account &&
                    user.GetProperty("email").GetString()==g.Email);
                void Native(JsonElement mount)
                {
                    bool Flag(string field)=>mount.GetProperty(field).GetBoolean();
                    var owner = mount.GetProperty("owner");
                    var rights = mount.GetProperty("permissions");
                    Require(mount.GetProperty("id").GetString()==g.Mount &&
                        mount.GetProperty("type").GetString()=="device" && mount.GetProperty("origin").GetString()=="hosted" &&
                        Flag("online") && Flag("isPrimary") && !Flag("isShared") &&
                        owner.GetProperty("id").GetString()==id && owner.GetProperty("email").GetString()==g.Email &&
                        mount.GetProperty("users").EnumerateArray().Single().GetProperty("id").GetString()==id &&
                        mount.GetProperty("groups").GetArrayLength()==0 && rights.GetProperty("OWNER").GetBoolean() &&
                        rights.GetProperty("READ").GetBoolean());
                }
                Native((await Read("mounts")).GetProperty("mounts").EnumerateArray().Single());
                Native(await Read("detail"));
                var shared = await Read("shared");
                Require(shared.EnumerateObject().Count()==1 && shared.GetProperty("files").GetArrayLength()==0);
            }
            await Identity();
            string? first = null;
            int count = 0;
            for (int pass=0;pass<2;pass++)
            {
                var root = await Read("info",g.Root);
                Require(root.GetProperty("type").GetString()=="dir" && root.GetProperty("name").GetString()==g.Root.Split('/')[^1] &&
                    (!root.TryGetProperty("path",out var path) || path.GetString()==g.Root));
                string? last = null;
                count = await Walk(g.Root,(parent,page)=>Get("list",parent==""?g.Root:g.Root+"/"+parent),
                    async m=>
                    {
                        if (pass!=0) return;
                        if (g.Restricted.Contains(m.Path)) m=m with { Restricted=true,MD5="" };
                        if (!m.Dir && !m.Restricted)
                        {
                            int slash = m.Path.LastIndexOf('/');
                            var info = await Read("info",g.Root+"/"+m.Path);
                            Require(Row(info,slash<0?"":m.Path[..slash],g.Root)==m);
                        }
                        await emit(m);
                    },(page,hash)=>
                    {
                        last = hash;
                        InspectionService.WriteOnce(Path.Combine(state,$"pass-{pass}-{page}.page"),Encoding.ASCII.GetBytes(hash));
                    },token);
                if (pass==0) first=last;
                else Require(last != null && last==first);
            }
            await Identity();
            return new(g.Binding,count,calls,g.Remaining);
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    private static SocketsHttpHandler Handler(Grant grant) => new()
    {
        UseProxy=false,UseCookies=false,AllowAutoRedirect=false,MaxResponseHeadersLength=16,
        ConnectCallback=async (context,token)=>
        {
            Require(context.DnsEndPoint.Host==Endpoint && context.DnsEndPoint.Port==443);
            var attempts = context.InitialRequestMessage.Options;
            lock (attempts)
            {
                var attempted = new HttpRequestOptionsKey<bool>("connection-attempted");
                Require(!attempts.TryGetValue(attempted,out _));
                attempts.Set(attempted,true);
            }
            var ip=IPAddress.Parse(grant.Addresses.Single());
            var socket = new Socket(ip.AddressFamily,SocketType.Stream,ProtocolType.Tcp);
            try { await socket.ConnectAsync(ip,443,token); return new NetworkStream(socket,true); }
            catch { socket.Dispose(); throw; }
        }
    };
}
#endif
