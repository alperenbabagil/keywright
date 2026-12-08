// The listener: plain TCP on 127.0.0.1, one request per connection (Connection: close). The path
// and token are checked as soon as the headers are in, before any body is kept. Every open
// connection can be cut at once (lock), so a client waiting on a call gets an error immediately.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Keywright.Core;

public sealed class McpHttpHost
{
    readonly IPAddress address;
    readonly int requestedPort;
    readonly Func<string> token;
    readonly Func<int, int, PeerProcess?> findPeer;
    readonly TimeSpan headerTimeout, requestTimeout;
    readonly ConcurrentDictionary<TcpClient, byte> open = new();
    TcpListener? listener;
    volatile bool stopped;

    public McpRouter Router { get; }
    public string Endpoint { get; }
    /// Called for each request: method, path, status.
    public Action<string, string, int>? OnRequest { get; set; }
    public int Port => (listener?.LocalEndpoint as IPEndPoint)?.Port ?? 0;
    public int OpenConnections => open.Count;

    /// findPeer(clientPort, serverPort) names the local process holding the client socket.
    public McpHttpHost(McpRouter router, int port, Func<string> token, Func<int, int, PeerProcess?> findPeer,
                       string endpoint = "/mcp", TimeSpan? headerTimeout = null, TimeSpan? requestTimeout = null)
    {
        Router = router; requestedPort = port; this.token = token; this.findPeer = findPeer; Endpoint = endpoint;
        address = IPAddress.Loopback;
        this.headerTimeout = headerTimeout ?? TimeSpan.FromSeconds(10);
        this.requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(30);
    }

    public void Start()
    {
        stopped = false;
        var l = new TcpListener(address, requestedPort);
        // Exclusive: no other process can bind the same port and collect tokens from clients.
        l.ExclusiveAddressUse = true;
        l.Start();
        listener = l;
        _ = AcceptLoop(l);
    }

    public void Stop()
    {
        stopped = true;
        try { listener?.Stop(); } catch { }
        listener = null;
        DropConnections();
    }

    /// Cuts every open connection without closing the listener or the sessions.
    public void DropConnections()
    {
        foreach (var c in open.Keys) { open.TryRemove(c, out _); try { c.Close(); } catch { } }
    }

    public void SetLocked(bool locked)
    {
        Router.SetLocked(locked);
        if (locked) DropConnections();
    }

    async Task AcceptLoop(TcpListener l)
    {
        while (!stopped)
        {
            TcpClient c;
            try { c = await l.AcceptTcpClientAsync(); }
            catch { if (stopped) return; continue; }
            if (stopped) { c.Close(); return; }
            open[c] = 0;
            _ = Serve(c);
        }
    }

    async Task Serve(TcpClient c)
    {
        try
        {
            using var whole = new CancellationTokenSource(requestTimeout);
            var stream = c.GetStream();
            var buf = new byte[64 * 1024];
            int count = 0;
            bool checkedHead = false;
            var headDeadline = DateTime.UtcNow + headerTimeout;
            RawRequest? req = null;
            while (true)
            {
                if (count == buf.Length)
                {
                    if (buf.Length >= HttpParser.MaxBody + 128 * 1024) { await Write(stream, "POST", "", 400, Text("request too large")); return; }
                    Array.Resize(ref buf, Math.Min(buf.Length * 2, HttpParser.MaxBody + 128 * 1024));
                }
                using var step = CancellationTokenSource.CreateLinkedTokenSource(whole.Token);
                if (!checkedHead) step.CancelAfter(headDeadline - DateTime.UtcNow < TimeSpan.Zero ? TimeSpan.Zero : headDeadline - DateTime.UtcNow);
                int n;
                try { n = await stream.ReadAsync(buf.AsMemory(count, buf.Length - count), step.Token); }
                catch (OperationCanceledException) { return; }
                if (n == 0) return;
                count += n;
                if (!checkedHead && HttpParser.ParseHead(buf, count) is RawRequest head)
                {
                    if (await Refuse(stream, head)) return;
                    checkedHead = true;
                }
                var parsed = HttpParser.Parse(buf, count);
                if (parsed.State == ParseState.Bad) { await Write(stream, "?", "?", 400, Text(parsed.Why ?? "bad request")); return; }
                if (parsed.State == ParseState.Done) { req = parsed.Request; break; }
            }
            // Checked again on the full request: the token may have been regenerated meanwhile.
            if (await Refuse(stream, req!)) return;
            PeerProcess? peer = null;
            if (c.Client.RemoteEndPoint is IPEndPoint remote) peer = findPeer(remote.Port, Port);
            var reply = await Router.HandleAsync(req!.Method, req.Header(McpRouter.SessionHeader), req.Body, peer);
            await Write(stream, req.Method, req.Path, reply.Status, reply);
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        finally
        {
            open.TryRemove(c, out _);
            try { c.Close(); } catch { }
        }
    }

    static HttpReply Text(string s) => new(400, new() { ["Content-Type"] = "text/plain" }, System.Text.Encoding.UTF8.GetBytes(s));

    async Task<bool> Refuse(NetworkStream s, RawRequest head)
    {
        if (head.Path != Endpoint)
        {
            await Write(s, head.Method, head.Path, 404, new HttpReply(404, new() { ["Content-Type"] = "text/plain" }, "Not Found"u8.ToArray()));
            return true;
        }
        if (!BearerToken.Matches(head.Header("Authorization"), token()))
        {
            var r = HttpReply.RpcError(401, -32001, "Unauthorized: missing or wrong bearer token");
            r.Headers["WWW-Authenticate"] = "Bearer realm=\"Keywright\"";
            await Write(s, head.Method, head.Path, 401, r);
            return true;
        }
        return false;
    }

    async Task Write(NetworkStream s, string method, string path, int status, HttpReply r)
    {
        OnRequest?.Invoke(method, path, status);
        var bytes = HttpParser.Response(status, r.Headers, r.Body);
        await s.WriteAsync(bytes);
        await s.FlushAsync();
    }
}
