using System.Net;
using System.Net.Sockets;
using System.Text;

using GenHTTP.Api.Content;
using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Protocol;

using GenHTTP.Modules.Functional;
using GenHTTP.Modules.IO;
using GenHTTP.Modules.ReverseProxy;

namespace GenHTTP.Testing.Acceptance;

[TestClass]
public class KontrolaProbe
{
    private static readonly Lock Sync = new();

    private sealed class Echo : IHandler
    {
        public ValueTask PrepareAsync(IServer server) => ValueTask.CompletedTask;

        public async ValueTask<IResponse?> HandleAsync(IRequest request)
        {
            var target = request.Header.Target.AsString(decode: false, remainingOnly: false);
            var has = request.HasBody;

            var read = "unread";

            if (!target.Contains("unread"))
            {
                var body = request.GetBody();
                read = body == null ? "null" : (await body.AsMemoryAsync()).Length.ToString();
            }

            return request.Respond().Content($"<{target} has={has} len={read}>").Build();
        }
    }

    private static void Log(string line)
    {
        lock (Sync)
        {
            File.AppendAllText(Environment.GetEnvironmentVariable("PROBE_OUT") ?? "probe.txt", line + "\n");
        }
    }

    private static async Task<string> RawAsync(int port, string data)
    {
        using var client = new TcpClient("127.0.0.1", port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.Latin1.GetBytes(data));

        var sb = new StringBuilder();
        var buffer = new byte[8192];
        var end = "eof";

        try
        {
            while (true)
            {
                using var cts = new CancellationTokenSource(3000);
                var n = await stream.ReadAsync(buffer, cts.Token);
                if (n == 0) break;
                sb.Append(Encoding.Latin1.GetString(buffer, 0, n));
            }
        }
        catch (OperationCanceledException) { end = "open"; }
        catch (IOException) { end = "reset"; }

        var text = sb.ToString();
        var found = System.Text.RegularExpressions.Regex.Matches(text, @"HTTP/1\.1 \d+|</[^>]*>").Select(m => m.Value.Replace("HTTP/1.1 ", ""));
        return string.Join(" ", found) + " [" + end + "]";
    }

    [TestMethod]
    [MultiEngineTest]
    public async Task Wire(ServerEngine engine)
    {
        await using var host = await TestHost.RunAsync(new Echo(), engine: engine);

        var cases = new (string Name, string Headers, string Body)[]
        {
            ("none", "", ""),
            ("0", "Content-Length: 0\r\n", ""),
            ("0-lower", "content-length: 0\r\n", ""),
            ("0-UPPER-nospace", "CONTENT-LENGTH:0\r\n", ""),
            ("0-ows", "Content-Length:  0 \t\r\n", ""),
            ("00", "Content-Length: 00\r\n", ""),
            ("0,0", "Content-Length: 0, 0\r\n", ""),
            ("+0", "Content-Length: +0\r\n", ""),
            ("-0", "Content-Length: -0\r\n", ""),
            ("empty", "Content-Length:\r\n", ""),
            ("0x0", "Content-Length: 0x0\r\n", ""),
            ("3", "Content-Length: 3\r\n", "123"),
            ("dup0-0", "Content-Length: 0\r\ncontent-length: 0\r\n", ""),
            ("dup0-3", "Content-Length: 0\r\nContent-Length: 3\r\n", "123"),
            ("dup3-0", "Content-Length: 3\r\nContent-Length: 0\r\n", "123"),
            ("0+TE", "Content-Length: 0\r\nTransfer-Encoding: chunked\r\n", "0\r\n\r\n"),
            ("te+0", "transfer-encoding: chunked\r\nContent-Length: 0\r\n", "0\r\n\r\n"),
            ("0+TE-identity", "Content-Length: 0\r\nTransfer-Encoding: identity\r\n", ""),
            ("TE", "Transfer-Encoding: chunked\r\n", "0\r\n\r\n"),
            ("space-colon", "Content-Length : 0\r\n", ""),
            ("space-colon-3", "Content-Length : 3\r\n", "123"),
            ("0+trailing123", "Content-Length: 0\r\n", "123"),
            ("0+expect", "Content-Length: 0\r\nExpect: 100-continue\r\n", ""),
        };

        foreach (var method in new[] { "GET", "HEAD", "POST" })
        {
            foreach (var path in new[] { "/a", "/unread" })
            {
                foreach (var c in cases)
                {
                    var data = $"{method} {path} HTTP/1.1\r\nHost: h\r\n{c.Headers}\r\n{c.Body}GET /second HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n";
                    Log($"WIRE {engine} {method} {path} {c.Name} => {await RawAsync(host.Port, data)}");
                }
            }
        }

        var many = string.Concat(Enumerable.Range(0, 50).Select(i => $"GET /{(i % 2 == 0 ? "a" : "unread")} HTTP/1.1\r\nHost: h\r\nContent-Length: 0\r\n\r\n")) + "GET /last HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n";
        var result = await RawAsync(host.Port, many);
        Log($"WIRE {engine} pipelined50 => 200s={result.Split(' ').Count(s => s == "200")} last={result.Contains("/last")}");
    }

    [TestMethod]
    [MultiEngineTest]
    public async Task ProxyCase(ServerEngine engine)
    {
        await using var upstream = await TestHost.RunAsync(new Echo(), engine: engine);
        await using var host = await TestHost.RunAsync(Proxy.Create().Upstream($"http://localhost:{upstream.Port}"), engine: engine, development: false);

        foreach (var method in new[] { "GET", "HEAD", "POST" })
        {
            foreach (var header in new[] { "", "Content-Length: 0\r\n", "content-length: 0\r\n", "content-type: text/plain\r\n" })
            {
                var data = $"{method} /p HTTP/1.1\r\nHost: h\r\n{header}Connection: close\r\n\r\n";
                Log($"PROXY {engine} {method} {header.Trim()} => {await RawAsync(host.Port, data)}");
            }
        }
    }

    [TestMethod]
    [MultiEngineTest]
    public async Task InlineAndUpgrade(ServerEngine engine)
    {
        await using var inline = await TestHost.RunAsync(Inline.Create().Get((string? q) => $"</inline {q}>"), engine: engine);
        await using var ws = await TestHost.RunAsync(GenHTTP.Modules.Websockets.Websocket.Functional().OnMessage(async (c, m) => await c.WriteAsync(m.Data)), engine: engine);

        foreach (var header in new[] { "", "Content-Length: 0\r\n" })
        {
            Log($"INLINE {engine} '{header.Trim()}' => {await RawAsync(inline.Port, $"GET /?q=x HTTP/1.1\r\nHost: h\r\n{header}Connection: close\r\n\r\n")}");
            Log($"INLINE404 {engine} '{header.Trim()}' => {await RawAsync(inline.Port, $"GET /nope HTTP/1.1\r\nHost: h\r\n{header}Connection: close\r\n\r\n")}");

            using var client = new TcpClient("127.0.0.1", ws.Port) { ReceiveTimeout = 4000 };
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: h\r\n{header}Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n"));
            var buffer = new byte[4096];
            var text = "";
            try
            {
                var n = stream.Read(buffer);
                text = Encoding.Latin1.GetString(buffer, 0, n).Split('\r')[0];
                await Task.Delay(200);
                stream.Write([0x81, 0x82, 0, 0, 0, 0, (byte)'h', (byte)'i']);
                n = stream.Read(buffer);
                text += " echo=" + Encoding.Latin1.GetString(buffer, 0, n).EndsWith("hi");
            }
            catch (IOException e) { text += " " + e.Message; }
            Log($"WS {engine} '{header.Trim()}' => {text}");
        }
    }

    [GenHTTP.Testing.Acceptance.Engine.Ioxide.IoxideTestMethod]
    public async Task Http2Ioxide()
    {
        await using var upstream = await TestHost.RunAsync(new Echo());

        foreach (var (name, handler) in new (string, IHandler)[] { ("echo", new Echo()), ("proxy", Proxy.Create().Upstream($"http://localhost:{upstream.Port}").Build()) })
        {
            var port = (ushort)TestHost.NextPort();
            var server = GenHTTP.Engine.Ioxide.Host.Create().Handler(handler).Bind(IPAddress.Loopback, port, HttpProtocols.Http1AndHttp2);
            await server.StartAsync();

            try
            {
                using var client = new HttpClient { DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact };

                foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head, HttpMethod.Post })
                {
                    foreach (var body in new[] { false, true })
                    {
                        using var request = new HttpRequestMessage(method, $"http://localhost:{port}/x") { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
                        if (body) request.Content = new ByteArrayContent([]);
                        using var response = await client.SendAsync(request);
                        Log($"H2 Ioxide {name} {method} cl0={body} => {(int)response.StatusCode} {(await response.Content.ReadAsStringAsync()).Split('\n')[0]}");
                    }
                }
            }
            finally { await server.StopAsync(); }
        }
    }
}
