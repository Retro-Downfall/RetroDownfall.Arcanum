using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Stable byte encoding of the existing evidence contracts. No reflection-based JSON.</summary>
internal static class Wire
{
    private static readonly JsonSerializerOptions CompactOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static void Require([DoesNotReturnIf(false)] bool valid, string reason)
    {
        if (!valid) throw new InvalidDataException(reason);
    }

    internal static string Text(this JsonNode? value) => value?.GetValue<string>() ?? throw new InvalidDataException("string");

    internal static bool Flag(this JsonNode? value) => value?.GetValue<bool>() ?? throw new InvalidDataException("boolean");

    internal static long Number(this JsonNode? value) => value is JsonValue v && v.TryGetValue<long>(out long n) ? n
        : value is JsonValue small && small.TryGetValue<int>(out int i) ? i : throw new InvalidDataException("integer");

    internal static JsonObject Copy(this JsonObject value) => value.DeepClone().AsObject();

    internal static JsonObject Parse(string text) => JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
    {
        AllowDuplicateProperties = false,
    })?.AsObject() ?? throw new InvalidDataException("json");

    internal static JsonObject Contract(string fileName)
    {
        using var stream = typeof(Wire).Assembly.GetManifestResourceStream(fileName)
            ?? throw new InvalidDataException("contract");

        using var reader = new StreamReader(stream);

        return Parse(reader.ReadToEnd());
    }

    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static string FileHash(string path)
    {
        using var stream = File.OpenRead(path);

        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    internal static string Digest(JsonNode? value) => Hash("arcanum.metamagic.evaluation.v1\0" + Canonical(value));

    internal static string Compact(JsonNode? value) => value?.ToJsonString(CompactOptions) ?? "null";

    internal static string Canonical(JsonNode? value)
    {
        var buffer = new StringBuilder();

        Append(value, buffer);

        return buffer.ToString();
    }

    private static void Append(JsonNode? node, StringBuilder text)
    {
        switch (node)
        {
            case JsonObject obj:
                text.Append('{');

                bool first = true;

                foreach (var field in obj.OrderBy(static p => p.Key, StringComparer.Ordinal))
                {
                    if (!first) text.Append(',');

                    first = false;

                    Quote(field.Key, text);

                    text.Append(':');

                    Append(field.Value, text);
                }

                text.Append('}');
                break;

            case JsonArray array:
                text.Append('[');

                for (int i = 0; i < array.Count; i++)
                {
                    if (i != 0) text.Append(',');

                    Append(array[i], text);
                }

                text.Append(']');
                break;

            case JsonValue value when value.TryGetValue<string>(out var s):
                Quote(s, text);
                break;

            case JsonValue value when value.TryGetValue<bool>(out var flag):
                text.Append(flag ? "true" : "false");
                break;

            case JsonValue value when value.TryGetValue<long>(out var l):
                text.Append(CultureInfo.InvariantCulture, $"{l}");
                break;

            case JsonValue value when value.TryGetValue<int>(out var i):
                text.Append(CultureInfo.InvariantCulture, $"{i}");
                break;

            case JsonValue value when value.TryGetValue<double>(out var d):
                Require(double.IsFinite(d), "number");

                var number = d.ToString("R", CultureInfo.InvariantCulture).Replace('E', 'e');

                if (Math.Abs(d) is >= 1e16 and < 1e17 && !number.Contains('e'))
                {
                    var digits = number.TrimStart('-').TrimEnd('0');

                    number = (d < 0 ? "-" : "") + (digits.Length > 1 ? digits.Insert(1, ".") : digits) + "e+16";
                }

                text.Append(number);

                if (!number.Contains('e') && !number.Contains('.')) text.Append(".0");
                break;

            case null:
                text.Append("null");
                break;

            default:
                throw new InvalidDataException("nonCanonicalValue");
        }
    }

    private static void Quote(string value, StringBuilder text)
    {
        text.Append('"');

        foreach (char c in value)
        {
            switch (c)
            {
                case '"': text.Append("\\\""); break;
                case '\\': text.Append("\\\\"); break;
                case '\b': text.Append("\\b"); break;
                case '\f': text.Append("\\f"); break;
                case '\n': text.Append("\\n"); break;
                case '\r': text.Append("\\r"); break;
                case '\t': text.Append("\\t"); break;
                case < ' ' or > '~': text.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}"); break;
                default: text.Append(c); break;
            }
        }

        text.Append('"');
    }
}
