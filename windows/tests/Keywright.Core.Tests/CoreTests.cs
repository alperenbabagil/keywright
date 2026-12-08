using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Keywright.Core;
using Xunit;

namespace Keywright.Core.Tests;

public class HttpParserTests
{
    static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public void ParsesContentLength()
    {
        var b = B("POST /mcp?x=1 HTTP/1.1\r\nHost: a\r\nContent-Length: 5\r\nauthorization: Bearer t\r\n\r\nhello");
        var r = HttpParser.Parse(b, b.Length);
        Assert.Equal(ParseState.Done, r.State);
        Assert.Equal("/mcp", r.Request!.Path);
        Assert.Equal("Bearer t", r.Request.Header("Authorization"));
        Assert.Equal("hello", Encoding.UTF8.GetString(r.Request.Body));
        Assert.Equal(b.Length, r.Consumed);
    }

    [Fact]
    public void IncompleteUntilBodyArrives()
    {
        var b = B("POST /mcp HTTP/1.1\r\nContent-Length: 10\r\n\r\nhel");
        Assert.Equal(ParseState.Incomplete, HttpParser.Parse(b, b.Length).State);
        Assert.NotNull(HttpParser.ParseHead(b, b.Length));
    }

    [Fact]
    public void ParsesChunked()
    {
        var b = B("POST /mcp HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n6\r\n world\r\n0\r\n\r\n");
        var r = HttpParser.Parse(b, b.Length);
        Assert.Equal(ParseState.Done, r.State);
        Assert.Equal("hello world", Encoding.UTF8.GetString(r.Request!.Body));
    }

    [Theory]
    [InlineData("-5")]
    [InlineData("zz")]
    [InlineData("FFFFFFFFF")]
    public void RejectsBadChunkSizes(string size)
    {
        var b = B($"POST /mcp HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n{size}\r\nhello\r\n0\r\n\r\n");
        Assert.Equal(ParseState.Bad, HttpParser.Parse(b, b.Length).State);
    }

    [Fact]
    public void RejectsHugeContentLength()
    {
        var b = B($"POST /mcp HTTP/1.1\r\nContent-Length: {HttpParser.MaxBody + 1}\r\n\r\n");
        Assert.Equal(ParseState.Bad, HttpParser.Parse(b, b.Length).State);
    }
}

public class TokenTests
{
    [Fact]
    public void MatchesOnlyTheExactBearer()
    {
        var t = BearerToken.Generate();
        Assert.True(t.Length >= 40);
        Assert.True(BearerToken.Matches("Bearer " + t, t));
        Assert.True(BearerToken.Matches("bearer " + t, t));
        Assert.False(BearerToken.Matches("Bearer " + t + "x", t));
        Assert.False(BearerToken.Matches(t, t));
        Assert.False(BearerToken.Matches(null, t));
        Assert.False(BearerToken.Matches("Bearer ", ""));
    }
}

public class AutoLockTests
{
    static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void LocksWhenIdleOrCapped()
    {
        var l = AutoLockLimits.Defaults;
        Assert.Null(l.Reason(T0.AddMinutes(14), T0, T0, false));
        Assert.NotNull(l.Reason(T0.AddMinutes(15), T0, T0, false));
        Assert.Null(l.Reason(T0.AddMinutes(30), T0, T0, busy: true));
        Assert.NotNull(l.Reason(T0.AddHours(4), T0, T0.AddHours(4), true));
    }

    [Fact]
    public void LoosenRules()
    {
        Assert.True(AutoLockLimits.Loosens(15, 0));
        Assert.True(AutoLockLimits.Loosens(15, 30));
        Assert.False(AutoLockLimits.Loosens(15, 5));
        Assert.False(AutoLockLimits.Loosens(0, 5));
        Assert.Equal("after 15 min idle, at most 4 h", AutoLockLimits.Defaults.Summary);
    }
}

public class PeerTests
{
    [Theory]
    [InlineData(@"C:\Users\a\AppData\Local\Programs\claude\claude.exe", "claude")]
    [InlineData(@"C:\Users\a\.local\share\claude\versions\2.1.319.exe", "claude 2.1.319")]
    [InlineData(@"C:\tools\node.exe", "node")]
    public void DisplayNames(string path, string name) => Assert.Equal(name, PeerProcess.DisplayName(path));

    [Fact]
    public void WhoNamesTheHostApp()
    {
        Assert.Equal("claude in Windows Terminal", new PeerProcess(1, @"C:\x\claude.exe", "Windows Terminal").Who);
        Assert.Equal("claude", new PeerProcess(1, @"C:\x\claude.exe").Who);
    }

    [Fact]
    public async Task ApprovalsAskOncePerProgramAndRefusalsResetAtLock()
    {
        int asks = 0;
        bool answer = false;
        var a = new ProgramApprovals(_ => { asks++; return Task.FromResult<bool?>(answer); });
        var p = new PeerProcess(5, @"C:\x\claude.exe", "Terminal");
        Assert.False(await a.AskAsync(p));
        Assert.False(await a.AskAsync(p with { Pid = 6 }));
        Assert.Equal(1, asks);
        a.LockReset();
        answer = true;
        Assert.True(await a.AskAsync(p));
        a.LockReset();
        Assert.True(await a.AskAsync(p));
        Assert.Equal(2, asks);
        a.ForgetAll();
        Assert.True(await a.AskAsync(p));
        Assert.Equal(3, asks);
        Assert.False(await a.AskAsync(null));
    }

    [Fact]
    public async Task NoAnswerIsNotRecorded()
    {
        int asks = 0;
        var a = new ProgramApprovals(_ => { asks++; return Task.FromResult<bool?>(null); });
        var p = new PeerProcess(5, @"C:\x\claude.exe");
        Assert.Null(await a.AskAsync(p));
        Assert.Null(await a.AskAsync(p));
        Assert.Equal(2, asks);
    }
}

public class KeyMapTests
{
    [Fact]
    public void NamesAndCodes()
    {
        Assert.Equal((ushort)0x1B, KeyMap.Lookup("esc"));
        Assert.Equal((ushort)0x08, KeyMap.Lookup("delete"));
        Assert.Equal((ushort)0x2E, KeyMap.Lookup("forwarddelete"));
        Assert.Equal((ushort)0x70, KeyMap.Lookup("F1"));
        Assert.Equal((ushort)'A', KeyMap.Lookup("a"));
        Assert.Equal((ushort)0x1B, KeyMap.Lookup("0x1b"));
        Assert.Equal((ushort)27, KeyMap.Lookup("27"));
        Assert.Null(KeyMap.Lookup("/"));
        Assert.Throws<ToolError>(() => KeyMap.Lookup("nonsense"));
    }

    [Fact]
    public void Modifiers()
    {
        Assert.Equal(Modifier.Alt, KeyMap.ParseModifier("opt"));
        Assert.Equal(Modifier.Win, KeyMap.ParseModifier("win"));
        var e = Assert.Throws<ToolError>(() => KeyMap.ParseModifier("cmd"));
        Assert.Contains("ctrl", e.Message);
    }

    [Fact]
    public void Combos()
    {
        var (m, k) = KeyMap.SplitCombo("ctrl+shift+t");
        Assert.Equal(new[] { Modifier.Ctrl, Modifier.Shift }, m);
        Assert.Equal("t", k);
        Assert.Equal("+", KeyMap.SplitCombo("ctrl++").key);
        Assert.Equal("+", KeyMap.SplitCombo("+").key);
    }
}

public class ArgsTests
{
    [Fact]
    public void TypedAccess()
    {
        var a = new Args(JsonNode.Parse("""{"x": 3, "s": "hi", "b": true, "l": ["a","b"], "p": [0, 2]}""") as JsonObject);
        Assert.Equal(3, a.ReqInt("x"));
        Assert.Equal("hi", a.Str("s"));
        Assert.True(a.Bool("b", false));
        Assert.Equal(new[] { "a", "b" }, a.Strings("l"));
        Assert.Equal(new[] { 0, 2 }, a.Ints("p"));
        Assert.Throws<ToolError>(() => a.Req("missing"));
        Assert.Throws<ToolError>(() => a.Double("s"));
        Assert.Throws<ToolError>(() => a.Enum("s", "x", "a", "b"));
    }
}

/// A tool host that records calls.
sealed class FakeTools : IToolHost
{
    public int Calls;
    public Func<Task>? During;
    public string Version => "test";
    public string Instructions => "test instructions";
    public JsonArray ListTools() => new(new JsonObject { ["name"] = "echo", ["inputSchema"] = S.Object() });
    public async Task<JsonObject> CallAsync(string name, JsonObject? arguments)
    {
        Calls++;
        if (During != null) await During();
        return new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "ran " + name }), ["isError"] = false };
    }
}

public class RouterTests
{
    static byte[] Msg(string method, int id, JsonObject? p = null) =>
        Encoding.UTF8.GetBytes(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = p ?? new JsonObject() }.ToJsonString());

    static readonly PeerProcess Me = new(42, @"C:\agent\claude.exe", "Terminal");

    static async Task<string> Init(McpRouter r, PeerProcess? peer = null)
    {
        var reply = await r.HandleAsync("POST", null, Msg("initialize", 1, new JsonObject { ["protocolVersion"] = "2025-03-26" }), peer ?? Me);
        Assert.Equal(200, reply.Status);
        var json = JsonNode.Parse(reply.Body)!;
        Assert.Equal("2025-03-26", json["result"]!["protocolVersion"]!.GetValue<string>());
        return reply.Headers[McpRouter.SessionHeader];
    }

    static async Task<JsonNode> Call(McpRouter r, string sid, PeerProcess? peer = null)
    {
        var reply = await r.HandleAsync("POST", sid, Msg("tools/call", 2, new JsonObject { ["name"] = "echo" }), peer ?? Me);
        Assert.Equal(200, reply.Status);
        return JsonNode.Parse(reply.Body)!["result"]!;
    }

    [Fact]
    public async Task LockedConnectsButRefusesCalls()
    {
        var tools = new FakeTools();
        int asks = 0;
        var r = new McpRouter(tools, TimeSpan.FromHours(1), locked: true) { Approve = _ => { asks++; return Task.FromResult<bool?>(true); } };
        var sid = await Init(r);
        Assert.Equal(0, asks);
        var list = await r.HandleAsync("POST", sid, Msg("tools/list", 3), Me);
        Assert.Equal("echo", JsonNode.Parse(list.Body)!["result"]!["tools"]![0]!["name"]!.GetValue<string>());
        var res = await Call(r, sid);
        Assert.True(res["isError"]!.GetValue<bool>());
        Assert.Contains("locked", res["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(0, tools.Calls);

        r.SetLocked(false);
        res = await Call(r, sid);
        Assert.False(res["isError"]!.GetValue<bool>());
        Assert.Equal(1, asks);
        await Call(r, sid);
        Assert.Equal(1, asks);

        // Locking clears session approval: the next call after unlocking asks again.
        r.SetLocked(true);
        r.SetLocked(false);
        await Call(r, sid);
        Assert.Equal(2, asks);
    }

    [Fact]
    public async Task RefusedSessionStaysRefusedUntilLock()
    {
        var tools = new FakeTools();
        var r = new McpRouter(tools, TimeSpan.FromHours(1), locked: true) { Approve = _ => Task.FromResult<bool?>(false) };
        var sid = await Init(r);
        r.SetLocked(false);
        Assert.Contains("refused", (await Call(r, sid))["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(0, tools.Calls);
    }

    [Fact]
    public async Task UnansweredPromptAsksAgainNextCall()
    {
        var tools = new FakeTools();
        bool? answer = null;
        var r = new McpRouter(tools, TimeSpan.FromHours(1), locked: true) { Approve = _ => Task.FromResult(answer) };
        var sid = await Init(r);
        r.SetLocked(false);
        Assert.Contains("didn't answer", (await Call(r, sid))["content"]![0]!["text"]!.GetValue<string>());
        answer = true;
        Assert.False((await Call(r, sid))["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SessionAnswersOnlyItsOwner()
    {
        var r = new McpRouter(new FakeTools(), TimeSpan.FromHours(1)) { Approve = _ => Task.FromResult<bool?>(true) };
        var sid = await Init(r);
        var other = await r.HandleAsync("POST", sid, Msg("tools/list", 3), Me with { Pid = 7 });
        Assert.Equal(403, other.Status);
    }

    [Fact]
    public async Task UnlockedInitializeAsksAndForbidsOnNo()
    {
        var r = new McpRouter(new FakeTools(), TimeSpan.FromHours(1)) { Approve = _ => Task.FromResult<bool?>(false) };
        var reply = await r.HandleAsync("POST", null, Msg("initialize", 1), Me);
        Assert.Equal(403, reply.Status);
    }

    [Fact]
    public async Task LockDuringCallDropsResult()
    {
        var tools = new FakeTools();
        McpRouter? r = null;
        tools.During = () => { r!.SetLocked(true); return Task.CompletedTask; };
        r = new McpRouter(tools, TimeSpan.FromHours(1));
        var sid = await Init(r);
        var res = await Call(r, sid);
        Assert.True(res["isError"]!.GetValue<bool>());
        Assert.Equal(1, tools.Calls);
    }

    [Fact]
    public async Task NotificationsGet202AndUnknownSessions404()
    {
        var r = new McpRouter(new FakeTools(), TimeSpan.FromHours(1));
        var sid = await Init(r);
        var n = await r.HandleAsync("POST", sid, Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""), Me);
        Assert.Equal(202, n.Status);
        Assert.Equal(404, (await r.HandleAsync("POST", "nope", Msg("tools/list", 1), Me)).Status);
        Assert.Equal(400, (await r.HandleAsync("POST", null, Msg("tools/list", 1), Me)).Status);
        Assert.Equal(200, (await r.HandleAsync("DELETE", sid, Array.Empty<byte>(), Me)).Status);
        Assert.Equal(404, (await r.HandleAsync("POST", sid, Msg("tools/list", 1), Me)).Status);
    }
}

public class HostTests
{
    [Fact]
    public async Task EndToEndOverLoopback()
    {
        var token = BearerToken.Generate();
        var router = new McpRouter(new FakeTools(), TimeSpan.FromHours(1)) { Approve = p => Task.FromResult<bool?>(p != null) };
        int? seenClientPort = null;
        var host = new McpHttpHost(router, 0, () => token, (client, server) =>
        {
            seenClientPort = client;
            return new PeerProcess(Environment.ProcessId, Environment.ProcessPath ?? "test");
        });
        host.Start();
        try
        {
            using var http = new HttpClient();
            var url = $"http://127.0.0.1:{host.Port}/mcp";
            var init = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""";

            var noAuth = await http.PostAsync(url, new StringContent(init, Encoding.UTF8, "application/json"));
            Assert.Equal(401, (int)noAuth.StatusCode);

            var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(init, Encoding.UTF8, "application/json") };
            req.Headers.Add("Authorization", "Bearer " + token);
            var ok = await http.SendAsync(req);
            Assert.Equal(200, (int)ok.StatusCode);
            Assert.True(ok.Headers.Contains(McpRouter.SessionHeader));
            Assert.NotNull(seenClientPort);

            var wrongPath = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{host.Port}/other") { Content = new StringContent("{}") };
            Assert.Equal(404, (int)(await http.SendAsync(wrongPath)).StatusCode);
        }
        finally { host.Stop(); }
    }
}
