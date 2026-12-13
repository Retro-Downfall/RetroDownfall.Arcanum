using System.Text.Json;

namespace RetroDownfall.Arcanum.Api.Intelligence;

internal sealed partial class OllamaQwenTokenizer
{
    internal const string OrnithEncodingId = "ornith1.5-mlx";

    private const string OrnithManifestDigest = "f0df8c3e9efc1c5a583b03d4885a55a9695fef5a96e5eebca1e6abeb65ae3e0a";

    private const string OrnithTokenizerDigest = "5f9e4d4901a92b997e463c1f46055088b6cca5ca61a6522d1b9f64c4bb81cb42";

    private const int OrnithTokenizerLength = 12_807_982;

    private const string OrnithTokenizerConfigDigest = "316230d6a809701f4db5ea8f8fc862bc3a6f3229c937c174e674ff3ca0a64ac8";

    private const int OrnithTokenizerConfigLength = 16_710;

    private const string OrnithModelConfigDigest = "8b28f3e42303041a2c4ec26d90429904a49397d2bd888a68d7ebaa5675b6e1c9";

    private const int OrnithModelConfigLength = 288;

    private static bool UsesQualifiedOrnithManifest(JsonElement root)
    {
        JsonElement config = root.GetProperty("config");

        return config.GetProperty("mediaType").GetString() == "application/vnd.docker.container.image.v1+json"
            && config.GetProperty("digest").GetString() == $"sha256:{OrnithModelConfigDigest}"
            && config.GetProperty("size").GetInt32() == OrnithModelConfigLength
            && UsesQualifiedMlxLayers(root, OrnithTokenizerDigest, OrnithTokenizerConfigDigest, promptTemplateDigest: null);
    }

    private static InferenceTextCounter? LoadOrnith(string blobs)
    {
        if (ReadPinned(Path.Combine(blobs, $"sha256-{OrnithModelConfigDigest}"), OrnithModelConfigLength, OrnithModelConfigDigest)
                is not { Length: OrnithModelConfigLength } configBytes
            || ReadPinned(Path.Combine(blobs, $"sha256-{OrnithTokenizerConfigDigest}"), OrnithTokenizerConfigLength, OrnithTokenizerConfigDigest)
                is not { Length: OrnithTokenizerConfigLength }
            || ReadPinned(Path.Combine(blobs, $"sha256-{OrnithTokenizerDigest}"), OrnithTokenizerLength, OrnithTokenizerDigest)
                is not { Length: OrnithTokenizerLength } tokenizerBytes)
        {
            return null;
        }

        using JsonDocument config = JsonDocument.Parse(configBytes);

        // The qualified Ollama release owns the renderer named in the model config.
        return config.RootElement.GetProperty("renderer").GetString() == "ornith"
            && config.RootElement.GetProperty("parser").GetString() == "ornith"
            ? LoadJsonTokenizer(OrnithEncodingId, tokenizerBytes) : null;
    }
}
