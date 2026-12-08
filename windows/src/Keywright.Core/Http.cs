// A small HTTP/1.1 request parser (Content-Length or chunked bodies), ported from the Mac
// version's HTTPHost.swift so both behave the same.
using System.Text;

namespace Keywright.Core;

public sealed class RawRequest
{
    public string Method { get; init; } = "";
    public string Path { get; init; } = "";
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body { get; set; } = Array.Empty<byte>();
    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
}

public enum ParseState { Incomplete, Bad, Done }

public readonly record struct ParseResult(ParseState State, RawRequest? Request = null, int Consumed = 0, string? Why = null);

public static class HttpParser
{
    /// Largest request body accepted, whether sent with Content-Length or chunked.
    public const int MaxBody = 32 * 1024 * 1024;
    const int MaxHead = 64 * 1024;
    static readonly byte[] Sep = "\r\n\r\n"u8.ToArray();
    static readonly byte[] Crlf = "\r\n"u8.ToArray();

    static int IndexOf(byte[] buf, int count, byte[] pat, int from)
    {
        for (int i = from; i <= count - pat.Length; i++)
        {
            int j = 0;
            while (j < pat.Length && buf[i + j] == pat[j]) j++;
            if (j == pat.Length) return i;
        }
        return -1;
    }

    /// The request line and headers once they have all arrived (the body may still be on its way),
    /// so the token can be checked before any body is buffered. Null while incomplete or malformed.
    public static RawRequest? ParseHead(byte[] buf, int count)
    {
        var (state, req, _, _) = Head(buf, count);
        return state == ParseState.Done ? req : null;
    }

    static (ParseState, RawRequest?, int end, string? why) Head(byte[] buf, int count)
    {
        int headEnd = IndexOf(buf, count, Sep, 0);
        if (headEnd < 0) return count > MaxHead ? (ParseState.Bad, null, 0, "headers too large") : (ParseState.Incomplete, null, 0, null);
        string text;
        try { text = new UTF8Encoding(false, true).GetString(buf, 0, headEnd); }
        catch { return (ParseState.Bad, null, 0, "bad header encoding"); }
        var lines = text.Split("\r\n");
        var requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2) return (ParseState.Bad, null, 0, "bad request line");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon < 0) continue;
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        var req = new RawRequest
        {
            Method = requestLine[0].ToUpperInvariant(),
            Path = requestLine[1].Split('?', 2)[0],
            Headers = headers,
        };
        return (ParseState.Done, req, headEnd + Sep.Length, null);
    }

    /// Parses one request from the front of buf[0..count).
    public static ParseResult Parse(byte[] buf, int count)
    {
        var (state, req, bodyStart, why) = Head(buf, count);
        if (state != ParseState.Done) return new ParseResult(state, Why: why);
        if (req!.Header("Transfer-Encoding")?.Contains("chunked", StringComparison.OrdinalIgnoreCase) == true)
        {
            int i = bodyStart;
            var body = new MemoryStream();
            while (true)
            {
                int lineEnd = IndexOf(buf, count, Crlf, i);
                if (lineEnd < 0) return new ParseResult(ParseState.Incomplete);
                var sizeText = Encoding.ASCII.GetString(buf, i, lineEnd - i).Split(';')[0].Trim();
                if (sizeText.Length == 0 || sizeText.Length > 8 || !sizeText.All(Uri.IsHexDigit))
                    return new ParseResult(ParseState.Bad, Why: "bad chunk size");
                int size = Convert.ToInt32(sizeText, 16);
                if (body.Length + size > MaxBody) return new ParseResult(ParseState.Bad, Why: "bad chunk size");
                int dataStart = lineEnd + 2;
                if (size == 0)
                {
                    // Optional trailers up to the blank line.
                    if (count >= dataStart + 2 && buf[dataStart] == '\r' && buf[dataStart + 1] == '\n')
                    { req.Body = body.ToArray(); return new ParseResult(ParseState.Done, req, dataStart + 2); }
                    int end = IndexOf(buf, count, Sep, lineEnd);
                    if (end < 0) return new ParseResult(ParseState.Incomplete);
                    req.Body = body.ToArray();
                    return new ParseResult(ParseState.Done, req, end + Sep.Length);
                }
                if (count < dataStart + size + 2) return new ParseResult(ParseState.Incomplete);
                body.Write(buf, dataStart, size);
                i = dataStart + size + 2;
            }
        }
        var cl = req.Header("Content-Length");
        int length = cl == null ? 0 : (int.TryParse(cl, out var n) ? n : -1);
        if (length < 0 || length > MaxBody) return new ParseResult(ParseState.Bad, Why: "bad Content-Length");
        if (count - bodyStart < length) return new ParseResult(ParseState.Incomplete);
        req.Body = buf.AsSpan(bodyStart, length).ToArray();
        return new ParseResult(ParseState.Done, req, bodyStart + length);
    }

    static readonly Dictionary<int, string> Reasons = new()
    {
        [200] = "OK", [202] = "Accepted", [400] = "Bad Request", [401] = "Unauthorized", [403] = "Forbidden",
        [404] = "Not Found", [405] = "Method Not Allowed", [406] = "Not Acceptable", [415] = "Unsupported Media Type",
        [500] = "Internal Server Error",
    };

    public static byte[] Response(int status, IReadOnlyDictionary<string, string> headers, byte[] body)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {status} {(Reasons.TryGetValue(status, out var r) ? r : "Status")}\r\n");
        foreach (var (k, v) in headers) sb.Append($"{k}: {v}\r\n");
        sb.Append($"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        var head = Encoding.UTF8.GetBytes(sb.ToString());
        var all = new byte[head.Length + body.Length];
        head.CopyTo(all, 0);
        body.CopyTo(all, head.Length);
        return all;
    }
}
