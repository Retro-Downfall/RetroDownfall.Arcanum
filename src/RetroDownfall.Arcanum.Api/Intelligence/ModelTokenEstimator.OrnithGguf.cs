using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Api.Intelligence;

public sealed partial class ModelTokenEstimator
{
    private static bool ToolSchemasMayBeRewritten(ChatOptions options)
    {
        if (options.Tools is not { Count: > 0 } tools)
        {
            return false;
        }

        // The OpenAI SDK uses a tool-level strict flag first, then the options default.
        bool strictByDefault = options.AdditionalProperties?.TryGetValue("strict", out object? value) == true
            && value is true;

        return tools.Any(tool => tool.AdditionalProperties?.TryGetValue("strict", out object? setting) == true
            && setting is bool strict ? strict : strictByDefault);
    }

    private static string RenderOrnithGgufTool(AIFunctionDeclaration function)
    {
        StringBuilder json = new("{\"type\": \"function\", \"function\": {\"name\": ");

        AppendOrnithJsonString(json, function.Name);

        json.Append(", \"description\": ");

        AppendOrnithJsonString(json, function.Description);

        json.Append(", \"parameters\": ");

        AppendOrnithJson(json, function.JsonSchema);

        return json.Append("}}").ToString();
    }

    private static void EstimateOrnithGgufToolArguments(
        Dictionary<ContextTokenSource, MutableEstimate> estimates,
        IDictionary<string, object?>? arguments,
        ResolvedModelTokenizationProfile profile,
        InferenceTextCounter tokenizer)
    {
        if (arguments is null)
        {
            return;
        }

        foreach ((string name, object? value) in arguments)
        {
            AddText(estimates, ContextTokenSource.Tools, name, profile, tokenizer);

            string? rendered = value switch
            {
                JsonElement { ValueKind: JsonValueKind.String } text => text.GetString(),
                JsonElement { ValueKind: JsonValueKind.True } => "True",
                JsonElement { ValueKind: JsonValueKind.False } => "False",
                JsonElement { ValueKind: JsonValueKind.Null } => "None",
                JsonElement element => AppendOrnithJson(new StringBuilder(), element).ToString(),
                bool flag => flag ? "True" : "False",
                float number => AppendOrnithJsonFloat(new StringBuilder(), number).ToString(),
                double number => AppendOrnithJsonFloat(new StringBuilder(), number).ToString(),
                decimal number => AppendOrnithJsonFloat(new StringBuilder(), (double)number).ToString(),
                null => "None",
                _ => FormatValue(value),
            };

            AddText(estimates, ContextTokenSource.Tools, rendered, profile, tokenizer, forceEstimated: true);
        }
    }

    // The pinned llama.cpp b13085 Jinja runtime renders non-ASCII characters directly and
    // inserts a space after delimiters outside strings. Count the projected JSON as text.
    private static StringBuilder AppendOrnithJson(StringBuilder json, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                json.Append('{');

                bool firstProperty = true;

                foreach (JsonProperty property in value.EnumerateObject())
                {
                    if (!firstProperty)
                    {
                        json.Append(", ");
                    }

                    firstProperty = false;

                    AppendOrnithJsonString(json, property.Name);

                    json.Append(": ");

                    AppendOrnithJson(json, property.Value);
                }

                return json.Append('}');

            case JsonValueKind.Array:
                json.Append('[');

                bool firstElement = true;

                foreach (JsonElement element in value.EnumerateArray())
                {
                    if (!firstElement)
                    {
                        json.Append(", ");
                    }

                    firstElement = false;

                    AppendOrnithJson(json, element);
                }

                return json.Append(']');

            case JsonValueKind.String:
                return AppendOrnithJsonString(json, value.GetString());

            case JsonValueKind.Number:
                if (value.TryGetInt64(out long number))
                {
                    return json.Append(number.ToString(CultureInfo.InvariantCulture));
                }

                if (value.TryGetUInt64(out ulong unsigned))
                {
                    // Go's modeled fields may round this to a double. Do not shorten an
                    // unsigned spelling to the string produced by an unchecked signed cast.
                    return json.Append(unsigned.ToString(CultureInfo.InvariantCulture));
                }

                return AppendOrnithJsonFloat(json, value.GetDouble());

            default:
                return json.Append(value.GetRawText());
        }
    }

    private static StringBuilder AppendOrnithJsonFloat(StringBuilder json, double value)
    {
        // Go marshals whole doubles in this range as full decimal integers. A preserved
        // JSON number can also arrive as a native Jinja float, so allow its decimal suffix.
        if (value is >= -9_223_372_036_854_775_808d and < 18_446_744_073_709_551_616d
            && double.IsInteger(value))
        {
            return json.Append(value.ToString("F0", CultureInfo.InvariantCulture)).Append(".0");
        }

        string text = value.ToString("R", CultureInfo.InvariantCulture);

        int exponent = text.IndexOf('E');

        if (exponent >= 0)
        {
            return json.Append(text.AsSpan(0, exponent)).Append('e').Append(text.AsSpan(exponent + 1));
        }

        json.Append(text);

        return double.IsFinite(value) && !text.Contains('.') ? json.Append(".0") : json;
    }

    private static StringBuilder AppendOrnithJsonString(StringBuilder json, string? value)
    {
        json.Append('"');

        foreach (char character in value.AsSpan())
        {
            string? escape = character switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\b' => "\\b",
                '\f' => "\\f",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => null,
            };

            if (escape is not null)
            {
                json.Append(escape);
            }
            else if (character < 0x20)
            {
                json.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                json.Append(character);
            }
        }

        return json.Append('"');
    }
}
