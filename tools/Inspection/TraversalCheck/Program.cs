using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using static Tree;

// This cursor protocol belongs to the loopback fixture. Live list responses
// carrying unknown continuation fields must fail closed.
using var server = new TcpListener(IPAddress.Loopback,0);
server.Start();
using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var stop = limit.Token;
var process = Process.GetCurrentProcess();
var clock = Stopwatch.StartNew();
using var client = new HttpClient(new SocketsHttpHandler {UseProxy=false,AllowAutoRedirect=false});
string url = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/";
long bytes=0;
var producer=Task.Run(async ()=>
{
    for (int page=0;page<1000;page++)
    {
        using var socket=await server.AcceptTcpClientAsync(stop);
        using var stream=socket.GetStream();
        using var reader=new StreamReader(stream);
        Require(await reader.ReadLineAsync(stop)==$"GET /{page} HTTP/1.1");
        while (await reader.ReadLineAsync(stop) is { Length: >0 }) { }
        var rows=Enumerable.Range(page*1000,1000).Select(i=>new {
            name=$"report-{i:D8}",type="file",size=(long)i<<23,modified=1700000000000L,hash="900150983cd24fb0d6963f7d28e17f72"});
        byte[] raw=JsonSerializer.SerializeToUtf8Bytes(new {files=rows,next=page<999?page+1:(int?)null});
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {raw.Length}\r\nConnection: close\r\n\r\n"),stop);
        await stream.WriteAsync(raw,stop);
        bytes+=raw.Length;
    }
});
using var cursor=new FileStream(Path.GetTempFileName(),FileMode.Open,FileAccess.ReadWrite,FileShare.None,4096,FileOptions.DeleteOnClose);
int seen=0;
int count=await Walk("/selected",(_,p)=>client.GetByteArrayAsync(url+p,stop),m=>
{
    Require(m.Path==$"report-{seen:D8}" && m.Size==((long)seen<<23) && !m.Restricted);
    seen++;
    return Task.CompletedTask;
},(page,hash)=>cursor.Write(Convert.FromHexString(hash)),stop,true);
await producer;
Require(count==1000000 && seen==count && cursor.Length==32000);
Console.WriteLine($"Synthetic HTTP members={count} pages=1000 bytes={bytes} ms={clock.ElapsedMilliseconds} peak={process.PeakWorkingSet64}");
foreach (var bad in new[]{"{\"files\":[],\"files\":[]}","{\"files\":[],\"next\":3}",
    "{\"files\":[{\"type\":\"dir\",\"name\":\"..\"}]}","{\"files\":[{\"type\":\"dir\",\"name\":\"%252e\"}]}",
    "{\"files\":[{\"type\":\"dir\",\"name\":\"A\"},{\"type\":\"dir\",\"name\":\"a\"}]}"})
{
    try { await Walk("/root",(_,_)=>Task.FromResult(Encoding.UTF8.GetBytes(bad)),_=>Task.CompletedTask,(_,_)=>{},stop); }
    catch (InvalidDataException) { continue; }
    throw new Exception("Invalid page accepted");
}
Console.WriteLine("Invalid pages rejected");
