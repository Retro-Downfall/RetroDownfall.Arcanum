using System.Text.Json;

namespace RetroDownfall.Arcanum.Api.Intelligence;

internal sealed partial class OllamaQwenTokenizer
{
    internal const string Qwen4EncodingId = "qwen4-mlx";

    internal const string Qwen4ManifestDigest = "c5356a2c1340901f1b0b5a72eb0db2137bae3b1cf8334967891f43bba684f405";

    private const string Qwen4Config = "5f29225ad2ea6f089f3ce0c735f292d6e96009bf99c3c135fd7d3b506e61fc0a";

    private const string Qwen4TokenizerConfig = "d096ca379ccaecfdaa4461bf05a7257fc287288647ad699cb63226d2fcc10bd8";

    private const string Qwen4Tokenizer = "acfb8b5f1aefe5b6705cb33f4bd82e0525efcd6c26658f26a15397696983262e";

    private static bool UsesQualifiedQwen4Manifest(JsonElement root)
    {
        var config = root.GetProperty("config");

        return config.GetProperty("mediaType").GetString() == "application/vnd.docker.container.image.v1+json"
            && config.GetProperty("digest").GetString() == $"sha256:{Qwen4Config}"
            && config.GetProperty("size").GetInt32() == 284
            && UsesQualifiedMlxLayers(root, Qwen4Tokenizer, Qwen4TokenizerConfig, promptTemplateDigest: null);
    }

    private static InferenceTextCounter? LoadQwen4(string blobs)
    {
        if (ReadPinned(Path.Combine(blobs, $"sha256-{Qwen4Config}"), 284, Qwen4Config) is not { Length: 284 } config
            || ReadPinned(Path.Combine(blobs, $"sha256-{Qwen4TokenizerConfig}"), 2661, Qwen4TokenizerConfig) is not { Length: 2661 }
            || ReadPinned(Path.Combine(blobs, $"sha256-{Qwen4Tokenizer}"), 13_305_274, Qwen4Tokenizer) is not { Length: 13_305_274 } bytes)
            return null;

        using var settings = JsonDocument.Parse(config);

        return settings.RootElement.GetProperty("renderer").GetString() == "qwen4"
            && settings.RootElement.GetProperty("parser").GetString() == "qwen4"
            ? LoadJsonTokenizer(Qwen4EncodingId, bytes) : null;
    }
}
