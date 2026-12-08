// MCP over Streamable HTTP (JSON responses, no SSE stream): one session per `initialize`, routed
// by the Mcp-Session-Id header. The rules match the Mac app's SessionRouter:
// while locked, clients still connect and list tools, but every tools/call is refused and nobody
// is asked to approve anything. A session made while locked asks at its first call after
// unlocking; a session only answers the process it was approved for.
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Keywright.Core;

public sealed record HttpReply(int Status, Dictionary<string, string> Headers, byte[] Body)
{
    public static HttpReply Json(int status, JsonNode node, Dictionary<string, string>? extra = null)
    {
        var h = new Dictionary<string, string> { ["Content-Type"] = "application/json" };
        if (extra != null) foreach (var (k, v) in extra) h[k] = v;
        return new HttpReply(status, h, Encoding.UTF8.GetBytes(node.ToJsonString()));
    }
    public static HttpReply Empty(int status) => new(status, new(), Array.Empty<byte>());
    public static HttpReply RpcError(int status, int code, string message, JsonNode? id = null) =>
        Json(status, new JsonObject { ["jsonrpc"] = "2.0", ["error"] = new JsonObject { ["code"] = code, ["message"] = message }, ["id"] = id?.DeepClone() });
}

/// What the router serves: the tool list and the calls.
public interface IToolHost
{
    string Version { get; }
    string Instructions { get; }
    JsonArray ListTools();
    /// Runs one call and returns an MCP CallToolResult ({content, structuredContent?, isError}).
    Task<JsonObject> CallAsync(string name, JsonObject? arguments);
}

public static class CallRefusal
{
    public const string Locked = "Keywright is locked: ask the user to unlock it (Windows Hello or password from the Keywright tray icon), then retry. Don't work around it by calling the endpoint from other processes (they are refused too) or by driving the PC some other way (PowerShell SendKeys, AutoHotkey, Python, etc.).";
    public const string Refused = "The PC's owner refused this connection: Keywright won't run tools for this program until it's locked and unlocked again.";
    public const string NoAnswer = "The PC's owner didn't answer the approval prompt in time (a Keywright window on the PC's screen). Ask them to watch for it, then retry.";
    public const string Unidentified = "Keywright couldn't identify the process on the other end of this connection, so it can't ask the owner to approve it.";

    public static JsonObject ToolError(string text) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = true,
    };
}

public sealed class McpRouter
{
    public static readonly string[] ProtocolVersions = { "2025-06-18", "2025-03-26", "2024-11-05" };
    public const string SessionHeader = "Mcp-Session-Id";

    sealed class Session
    {
        public DateTime LastUsed;
        public int? Owner;
        public bool Approved, Refused;
    }

    readonly Dictionary<string, Session> sessions = new();
    readonly object gate = new();
    readonly IToolHost tools;
    readonly TimeSpan idleTimeout;
    int epoch;

    /// Asked before a session may run tools; null = every authenticated client may.
    public Func<PeerProcess?, Task<bool?>>? Approve { get; set; }
    public bool Locked { get; private set; }

    public McpRouter(IToolHost tools, TimeSpan idleTimeout, bool locked = false)
    {
        this.tools = tools; this.idleTimeout = idleTimeout; Locked = locked;
    }

    public int Count { get { lock (gate) return sessions.Count; } }

    public void SetLocked(bool l)
    {
        lock (gate)
        {
            if (l == Locked) return;
            Locked = l;
            if (l) ResetApprovals();
        }
    }

    /// Every session asks again at its next tool call.
    public void ForgetApprovals() { lock (gate) ResetApprovals(); }

    void ResetApprovals()
    {
        epoch++;
        foreach (var s in sessions.Values) { s.Approved = false; s.Refused = false; }
    }

    void Expire()
    {
        var now = DateTime.UtcNow;
        foreach (var sid in sessions.Where(kv => now - kv.Value.LastUsed > idleTimeout).Select(kv => kv.Key).ToList())
            sessions.Remove(sid);
    }

    public async Task<HttpReply> HandleAsync(string method, string? sessionId, byte[] body, PeerProcess? peer)
    {
        Session? s;
        lock (gate)
        {
            Expire();
            s = sessionId != null && sessions.TryGetValue(sessionId, out var found) ? found : null;
            if (s != null)
            {
                if (s.Owner is int owner && peer?.Pid != owner)
                    return HttpReply.RpcError(403, -32600, "Forbidden: this session belongs to another process");
                s.LastUsed = DateTime.UtcNow;
            }
        }
        if (s != null)
        {
            switch (method)
            {
                case "DELETE":
                    lock (gate) sessions.Remove(sessionId!);
                    return HttpReply.Empty(200);
                case "GET":
                    // No server-initiated stream: allowed by the spec.
                    return new HttpReply(405, new() { ["Allow"] = "POST, DELETE" }, Array.Empty<byte>());
                case "POST":
                    return await PostAsync(sessionId!, s, body, peer);
                default:
                    return new HttpReply(405, new() { ["Allow"] = "POST, DELETE" }, Array.Empty<byte>());
            }
        }
        if (method == "POST" && ParseObject(body) is JsonObject init && init["method"]?.GetValue<string>() == "initialize" && init["id"] != null)
        {
            bool approved = true;
            int? owner = null;
            if (Approve is { } approve)
            {
                owner = peer?.Pid;
                bool locked; lock (gate) locked = Locked;
                if (locked)
                {
                    // Connect now, ask at the first tool call after unlocking. Someone we can't
                    // identify could never be asked, so they're refused.
                    if (peer == null) { _ = await approve(null); return Forbidden; }
                    approved = false;
                }
                else if (await approve(peer) != true) return Forbidden;
            }
            var sid = Guid.NewGuid().ToString();
            lock (gate) sessions[sid] = new Session { LastUsed = DateTime.UtcNow, Owner = owner, Approved = approved };
            return HttpReply.Json(200, Result(init["id"], InitializeResult(init)), new() { [SessionHeader] = sid });
        }
        if (sessionId != null) return HttpReply.RpcError(404, -32001, "Not Found: Session not found or expired");
        return HttpReply.RpcError(400, -32600, $"Bad Request: Missing {SessionHeader} header");
    }

    static readonly HttpReply Forbidden = HttpReply.RpcError(403, -32600, "Forbidden: the PC's owner did not approve this connection");

    JsonObject InitializeResult(JsonObject init)
    {
        var asked = init["params"]?["protocolVersion"]?.GetValue<string>();
        var version = asked != null && ProtocolVersions.Contains(asked) ? asked : ProtocolVersions[0];
        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = "Keywright", ["version"] = tools.Version },
            ["instructions"] = tools.Instructions,
        };
    }

    static JsonNode? ParseNode(byte[] body)
    {
        try { return JsonNode.Parse(body); } catch (JsonException) { return null; }
    }
    static JsonObject? ParseObject(byte[] body) => ParseNode(body) as JsonObject;

    static JsonObject Result(JsonNode? id, JsonNode result) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };
    static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    async Task<HttpReply> PostAsync(string sid, Session s, byte[] body, PeerProcess? peer)
    {
        var node = ParseNode(body);
        if (node == null) return HttpReply.RpcError(400, -32700, "Parse error");
        if (node is JsonArray batch)
        {
            var replies = new JsonArray();
            foreach (var item in batch)
                if (item is JsonObject o && await One(sid, o, peer) is JsonObject r) replies.Add(r);
            return replies.Count == 0 ? HttpReply.Empty(202) : HttpReply.Json(200, replies);
        }
        if (node is not JsonObject msg) return HttpReply.RpcError(400, -32600, "Invalid Request");
        var reply = await One(sid, msg, peer);
        return reply == null ? HttpReply.Empty(202) : HttpReply.Json(200, reply);
    }

    /// One JSON-RPC message: a reply for requests, null for notifications and responses.
    async Task<JsonObject?> One(string sid, JsonObject msg, PeerProcess? peer)
    {
        var id = msg["id"];
        var method = msg["method"]?.GetValue<string>();
        if (method == null || id == null) return null;   // notification or a response to us
        switch (method)
        {
            case "ping": return Result(id, new JsonObject());
            case "initialize": return Result(id, InitializeResult(msg));
            case "tools/list": return Result(id, new JsonObject { ["tools"] = tools.ListTools() });
            case "tools/call":
                var p = msg["params"] as JsonObject;
                var name = p?["name"]?.GetValue<string>();
                if (name == null) return Error(id, -32602, "Invalid params: name is required");
                if (await GateAsync(sid, peer) is string refusal) return Result(id, CallRefusal.ToolError(refusal));
                var result = await tools.CallAsync(name, p!["arguments"] as JsonObject);
                // Locked while it ran: the result must not leave.
                lock (gate) if (Locked) return Result(id, CallRefusal.ToolError(CallRefusal.Locked));
                return Result(id, result);
            default: return Error(id, -32601, $"Method not found: {method}");
        }
    }

    /// Null when session sid may run a tool now; otherwise why not. Asks the owner (once per
    /// session per unlock) when the session isn't approved yet.
    async Task<string?> GateAsync(string sid, PeerProcess? peer)
    {
        int before;
        lock (gate)
        {
            if (Locked) return CallRefusal.Locked;
            if (!sessions.TryGetValue(sid, out var s)) return CallRefusal.Locked;
            if (s.Approved || Approve == null) return null;
            if (s.Refused) return CallRefusal.Refused;
            before = epoch;
        }
        if (peer == null) { _ = await Approve!(null); return CallRefusal.Unidentified; }
        var ok = await Approve!(peer);
        lock (gate)
        {
            // A lock while the prompt was up wins over its answer.
            if (Locked || epoch != before) return CallRefusal.Locked;
            if (!sessions.TryGetValue(sid, out var s)) return CallRefusal.Locked;
            if (ok == null) return CallRefusal.NoAnswer;
            if (ok.Value) { s.Approved = true; return null; }
            s.Refused = true;
            return CallRefusal.Refused;
        }
    }
}
