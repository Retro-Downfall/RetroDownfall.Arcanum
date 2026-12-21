using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.ML.Tokenizers;
using RetroDownfall.Arcanum.Infrastructure.Security;

namespace RetroDownfall.Arcanum.Api.Intelligence;

internal sealed partial class OllamaQwenTokenizer
{
    internal const string OrnithGgufEncodingId = "ornith1.5-gguf";

    internal const string OrnithGgufManifestDigest = "6ae936bc186a0c5cdcbb7c1b4268a34979610cba71eed44529b73d1c4cf0c2db";

    private const string OrnithGgufConfigDigest = "b06542afef365e6d5d3826dcfe5285d7ef6561ff151e895a7eb93d0e99c2660f";

    private const string OrnithGgufModelDigest = "93335cdb8ddf658ad1891a41b13e7b0d91c4590e1a9a3d5b8d4f2fce1eff1f5c";

    private const string OrnithGgufProjectorDigest = "dba9e757964f42ed362e94bede671d9dd4639e832913dd83588527ba281734a7";

    private const long OrnithGgufModelLength = 102_380_498_912;

    private const int OrnithGgufMetadataLength = 10_942_968;

    private const string OrnithGgufMetadataDigest = "7f2ebb1dd7f319a797919512ce166ef59d93568ebb8ca0e4705d87d893a741dd";

    internal static bool UsesQualifiedOrnithGgufManifest(byte[] bytes)
    {
        using JsonDocument document = JsonDocument.Parse(bytes, ManifestJsonOptions);

        JsonElement root = document.RootElement;

        JsonElement config = root.GetProperty("config");

        JsonElement layers = root.GetProperty("layers");

        return root.GetProperty("schemaVersion").GetInt32() == 2
            && root.GetProperty("mediaType").GetString() == ManifestMediaType
            && config.GetProperty("mediaType").GetString() == "application/vnd.docker.container.image.v1+json"
            && config.GetProperty("digest").GetString() == $"sha256:{OrnithGgufConfigDigest}"
            && config.GetProperty("size").GetInt32() == 487
            && layers.GetArrayLength() == 2
            && layers[0].GetProperty("mediaType").GetString() == "application/vnd.ollama.image.model"
            && layers[0].GetProperty("digest").GetString() == $"sha256:{OrnithGgufModelDigest}"
            && layers[0].GetProperty("size").GetInt64() == OrnithGgufModelLength
            && layers[1].GetProperty("mediaType").GetString() == "application/vnd.ollama.image.projector"
            && layers[1].GetProperty("digest").GetString() == $"sha256:{OrnithGgufProjectorDigest}"
            && layers[1].GetProperty("size").GetInt64() == 912_263_200;
    }

    internal static InferenceTextCounter? LoadOrnithGguf(string blobs)
    {
        if (ReadPinned(Path.Combine(blobs, $"sha256-{OrnithGgufConfigDigest}"), 487, OrnithGgufConfigDigest) is not { Length: 487 } configBytes
            || SecureFileReader.TryOpenRegularFile(Path.Combine(blobs, $"sha256-{OrnithGgufModelDigest}"),
                expectedIdentity: null, out FileStream? stream, out _) != SecureFileOpenStatus.Success)
        {
            return null;
        }

        byte[] metadata;

        using (stream)
        {
            if (stream!.Length != OrnithGgufModelLength)
            {
                return null;
            }

            metadata = GC.AllocateUninitializedArray<byte>(OrnithGgufMetadataLength);

            stream.ReadExactly(metadata);

            if (!SHA256.HashData(metadata).AsSpan().SequenceEqual(Convert.FromHexString(OrnithGgufMetadataDigest)))
            {
                return null;
            }
        }

        using JsonDocument config = JsonDocument.Parse(configBytes, ManifestJsonOptions);

        if (config.RootElement.GetProperty("model_format").GetString() != "gguf"
            || config.RootElement.GetProperty("model_family").GetString() != "qwen35moe")
        {
            return null;
        }

        using BinaryReader reader = new(new MemoryStream(metadata, writable: false), StrictUtf8);

        if (reader.ReadUInt32() != 0x46554747 || reader.ReadUInt32() != 3)
        {
            return null;
        }

        // The authenticated prefix binds the qwen35 pre-tokenizer and template as well as both arrays.
        reader.BaseStream.Position = 1_554;

        string[] tokens = ReadGgufStringArray(reader, "tokenizer.ggml.tokens", GgufTokenCount);

        reader.BaseStream.Position = 5_848_286;

        string[] mergeRules = ReadGgufStringArray(reader, "tokenizer.ggml.merges", GgufMergeCount);

        using MemoryStream vocabulary = new();

        using (Utf8JsonWriter writer = new(vocabulary))
        {
            writer.WriteStartObject();

            for (int i = 0; i < GgufBaseTokenCount; i++)
            {
                writer.WriteNumber(tokens[i], i);
            }

            writer.WriteEndObject();
        }

        vocabulary.Position = 0;

        using MemoryStream merges = new();

        using (StreamWriter writer = new(merges, Encoding.UTF8, leaveOpen: true))
        {
            writer.WriteLine("#version: 0.2");

            foreach (string rule in mergeRules)
            {
                writer.WriteLine(rule);
            }
        }

        merges.Position = 0;

        BpeTokenizer tokenizer = BpeTokenizer.Create(vocabulary, merges);

        return new InferenceTextCounter(OrnithGgufEncodingId,
            text => CountText(tokenizer, text, countNonAsciiByBytes: true));
    }
}
