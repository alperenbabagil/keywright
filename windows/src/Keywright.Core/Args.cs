// Typed access to a tool call's arguments, with errors an agent can act on.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Keywright.Core;

public sealed class ToolError : Exception { public ToolError(string m) : base(m) { } }

public sealed class Args
{
    readonly JsonObject o;
    public Args(JsonObject? o) { this.o = o ?? new JsonObject(); }
    public JsonObject Raw => o;
    public bool Has(string k) => o[k] != null;

    static string Kind(JsonNode n) => n.GetValueKind() switch
    {
        JsonValueKind.String => "string", JsonValueKind.Number => "number", JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Array => "array", JsonValueKind.Object => "object", _ => "null",
    };

    public double? Double(string k)
    {
        var n = o[k];
        if (n == null) return null;
        if (n.GetValueKind() == JsonValueKind.Number) return n.GetValue<double>();
        if (n.GetValueKind() == JsonValueKind.String && double.TryParse(n.GetValue<string>(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)) return d;
        throw new ToolError($"{k} must be a number, got {Kind(n)}");
    }
    public double Double(string k, double dflt) => Double(k) ?? dflt;
    public double Req(string k) => Double(k) ?? throw new ToolError($"{k} is required");

    public int? Int(string k)
    {
        var d = Double(k);
        if (d == null) return null;
        if (d != Math.Floor(d.Value) || Math.Abs(d.Value) > int.MaxValue) throw new ToolError($"{k} must be an integer");
        return (int)d.Value;
    }
    public int Int(string k, int dflt) => Int(k) ?? dflt;
    public int ReqInt(string k) => Int(k) ?? throw new ToolError($"{k} is required");

    public bool? Bool(string k)
    {
        var n = o[k];
        if (n == null) return null;
        return n.GetValueKind() switch
        {
            JsonValueKind.True => true, JsonValueKind.False => false,
            _ => throw new ToolError($"{k} must be true or false"),
        };
    }
    public bool Bool(string k, bool dflt) => Bool(k) ?? dflt;

    public string? Str(string k)
    {
        var n = o[k];
        if (n == null) return null;
        if (n.GetValueKind() == JsonValueKind.String) return n.GetValue<string>();
        if (n.GetValueKind() == JsonValueKind.Number) return n.ToJsonString();
        throw new ToolError($"{k} must be a string, got {Kind(n)}");
    }
    public string Str(string k, string dflt) => Str(k) ?? dflt;
    public string ReqStr(string k) => Str(k) ?? throw new ToolError($"{k} is required");

    public List<string>? Strings(string k)
    {
        var n = o[k];
        if (n == null) return null;
        if (n.GetValueKind() == JsonValueKind.String) return new() { n.GetValue<string>() };
        if (n is not JsonArray a) throw new ToolError($"{k} must be an array of strings");
        return a.Select(x => x?.GetValueKind() == JsonValueKind.String ? x.GetValue<string>() : throw new ToolError($"{k} must be an array of strings")).ToList();
    }

    public List<int>? Ints(string k)
    {
        var n = o[k];
        if (n == null) return null;
        if (n is not JsonArray a) throw new ToolError($"{k} must be an array of integers");
        return a.Select(x => x?.GetValueKind() == JsonValueKind.Number ? (int)x.GetValue<double>() : throw new ToolError($"{k} must be an array of integers")).ToList();
    }

    public Args? Object(string k)
    {
        var n = o[k];
        if (n == null) return null;
        return n is JsonObject obj ? new Args(obj) : throw new ToolError($"{k} must be an object");
    }

    public string Enum(string k, string dflt, params string[] allowed)
    {
        var v = Str(k) ?? dflt;
        if (!allowed.Contains(v)) throw new ToolError($"{k} must be one of {string.Join(", ", allowed)}");
        return v;
    }
}

/// JSON Schema shorthands for tool input schemas.
public static class S
{
    public static JsonObject Str(string d) => new() { ["type"] = "string", ["description"] = d };
    public static JsonObject Num(string d) => new() { ["type"] = "number", ["description"] = d };
    public static JsonObject Int(string d) => new() { ["type"] = "integer", ["description"] = d };
    public static JsonObject Bool(string d) => new() { ["type"] = "boolean", ["description"] = d };
    public static JsonObject Strs(string d) => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = d };
    public static JsonObject Ints(string d) => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" }, ["description"] = d };
    public static JsonObject Enum(string d, params string[] values) => new() { ["type"] = "string", ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()), ["description"] = d };
    public static JsonObject Obj(string d, JsonObject props) => new() { ["type"] = "object", ["description"] = d, ["properties"] = props };

    public static JsonObject Object(JsonObject? props = null, params string[] required)
    {
        var o = new JsonObject { ["type"] = "object", ["properties"] = props ?? new JsonObject() };
        if (required.Length > 0) o["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray());
        return o;
    }
}
