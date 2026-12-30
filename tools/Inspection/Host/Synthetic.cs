#if MANAGED
using System.Net;

internal sealed class Synthetic(Grant grant) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get || request.Headers.Authorization?.Scheme!="Basic" ||
            request.RequestUri?.Host!="app.koofr.net") throw new InvalidDataException();
        var owner = new { id="synthetic",email=grant.Email };
        var mount = new { id=grant.Mount,owner,users=new[]{owner},groups=Array.Empty<string>(),type="device",
            origin="hosted",online=true,isPrimary=true,isShared=false,permissions=new{OWNER=true,READ=true} };
        var example = new {name="example.txt",type="file",modified=1700000000000L,size=3,hash="900150983cd24fb0d6963f7d28e17f72"};
        var large = new {name="large.txt",type="file",modified=1700000000000L,size=1L<<34,hash="900150983cd24fb0d6963f7d28e17f72"};
        var key = WebUtility.UrlDecode(request.RequestUri.Query.Split('=').Last());
        object response = request.RequestUri.AbsolutePath.Split('/').Last() switch
        {
            "user"=>owner, "mounts"=>new{mounts=new[]{mount}}, "primary"=>mount,
            "shared"=>new{files=Array.Empty<object>()},
            "info" when key==grant.Root =>new{name="example",type="dir"},
            "list" when key==grant.Root =>new{files=new object[]{example,large}},
            "info" when key==grant.Root+"/example.txt"=>example,
            "info" when key==grant.Root+"/large.txt"=>large,
            _=>throw new InvalidDataException()
        };
        var body = System.Text.Json.JsonSerializer.Serialize(response);
        if (request.RequestUri.AbsolutePath.EndsWith("/list",StringComparison.Ordinal))
            body = body.PadRight(32768);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content=new StringContent(body,System.Text.Encoding.UTF8,"application/json")
        });
    }
}
#endif
