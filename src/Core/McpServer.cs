using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YMM4AIChatEdit.Core;

public sealed record McpTool(string Name, string Description, JObject Schema, Func<JObject, Task<JArray>> Run);

public sealed class McpServer : IDisposable
{
    readonly HttpListener listener = new();
    readonly Dictionary<string, McpTool> tools;
    readonly byte[] expected;

    public string Url { get; }
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public McpServer(IEnumerable<McpTool> tools)
    {
        this.tools = tools.ToDictionary(t => t.Name);
        expected = Encoding.UTF8.GetBytes("Bearer " + Token);
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Url = $"http://localhost:{port}/mcp";
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        _ = Task.Run(LoopAsync);
    }

    async Task LoopAsync()
    {
        while (listener.IsListening)
        {
            try { _ = HandleAsync(await listener.GetContextAsync()); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
        }
    }

    async Task HandleAsync(HttpListenerContext c)
    {
        try
        {
            var auth = Encoding.UTF8.GetBytes(c.Request.Headers["Authorization"] ?? "");
            if (!CryptographicOperations.FixedTimeEquals(auth, expected) || c.Request.Headers["Origin"] is not null) { c.Response.StatusCode = 401; return; }
            if (c.Request.HttpMethod != "POST") { c.Response.StatusCode = 405; return; }
            using var reader = new StreamReader(c.Request.InputStream, Encoding.UTF8);
            var request = (JObject)ItemJson.Parse(await reader.ReadToEndAsync());
            if (request["id"] is not { } id) { c.Response.StatusCode = 202; return; }
            if ((string?)request["method"] == "tools/call" && c.Request.Headers["Accept"]?.Contains("text/event-stream") == true)
            {
                await StreamCallAsync(c.Response, id, request["params"] as JObject ?? []);
                return;
            }
            var response = new JObject { ["jsonrpc"] = "2.0", ["id"] = id };
            try { response["result"] = await DispatchAsync((string?)request["method"], request["params"] as JObject ?? []); }
            catch (NotSupportedException e) { response["error"] = new JObject { ["code"] = -32601, ["message"] = e.Message }; }
            var body = Encoding.UTF8.GetBytes(response.ToString(Formatting.None));
            c.Response.ContentType = "application/json";
            await c.Response.OutputStream.WriteAsync(body);
        }
        catch (Exception) when (!listener.IsListening) { }
        catch (Exception) { try { c.Response.StatusCode = 400; } catch (InvalidOperationException) { } }
        finally { try { c.Response.Close(); } catch (Exception) {  } }
    }

    async Task StreamCallAsync(HttpListenerResponse response, JToken id, JObject p)
    {
        response.ContentType = "text/event-stream";
        response.Headers["Cache-Control"] = "no-cache";
        response.SendChunked = true;
        async Task Send(string text)
        {
            await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(text));
            await response.OutputStream.FlushAsync();
        }
        static string Event(JObject message) => $"event: message\ndata: {message.ToString(Formatting.None)}\n\n";
        await Send(": start\n\n");
        var work = CallAsync((string?)p["name"] ?? "", p["arguments"] as JObject ?? []);
        for (var n = 1; await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(10))) != work; n++)
            await Send(p["_meta"]?["progressToken"] is { } key
                ? Event(new JObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/progress", ["params"] = new JObject { ["progressToken"] = key, ["progress"] = n } })
                : ": waiting\n\n");
        await Send(Event(new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = await work }));
    }

    async Task<JObject> DispatchAsync(string? method, JObject p) => method switch
    {
        "initialize" => new JObject
        {
            ["protocolVersion"] = p["protocolVersion"] ?? "2025-06-18",
            ["capabilities"] = new JObject { ["tools"] = new JObject() },
            ["serverInfo"] = new JObject { ["name"] = "ymm4", ["version"] = "0.1.0" },
        },
        "ping" => [],
        "tools/list" => new JObject { ["tools"] = new JArray(tools.Values.Select(t => new JObject { ["name"] = t.Name, ["description"] = t.Description, ["inputSchema"] = t.Schema })) },
        "tools/call" => await CallAsync((string?)p["name"] ?? "", p["arguments"] as JObject ?? []),
        _ => throw new NotSupportedException($"Unknown method: {method}"),
    };

    async Task<JObject> CallAsync(string name, JObject args)
    {
        try
        {
            if (!tools.TryGetValue(name, out var tool)) throw new EditException($"{name} という道具はありません。");
            return new JObject { ["content"] = await tool.Run(args) };
        }
        catch (Exception e)
        {
            var message = e is EditException ? e.Message : $"{e.GetType().Name}: {e.Message}";
            return new JObject { ["isError"] = true, ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = message }) };
        }
    }

    public void Dispose() => listener.Close();
}
