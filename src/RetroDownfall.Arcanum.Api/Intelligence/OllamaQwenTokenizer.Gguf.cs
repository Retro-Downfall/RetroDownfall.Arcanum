using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.ML.Tokenizers;
using RetroDownfall.Arcanum.Infrastructure.Security;

namespace RetroDownfall.Arcanum.Api.Intelligence;

internal sealed partial class OllamaQwenTokenizer
{
    internal const string GgufEncodingId = "qwen3.8-flash-next-gguf";

    internal const string GgufManifestDigest = "f9cd258de5323a15a04b9b732dda1fae53ef34563d79201b55e10bd8dd659723";

    private const string GgufConfigDigest = "9856be5e3a8f0fcda2ee399fe3a64dd39f17d838eee6252adb36b0c5bfe5d1a8";

    private const string GgufFirstShardDigest = "24cf0996d7c342471b184910608d60e245774691112d44f17aac9b5a3f72f77c";

    private const int GgufFirstShardLength = 538_628_576;

    private const string GgufMetadataDigest = "527f107239f46c16d1d7d138aae40fd6cb056e1fe39f9d385424f600115f3e3b";

    private const int GgufMetadataLength = 10_945_786;

    private const int GgufBaseTokenCount = 248_044;

    private const int GgufTokenCount = 248_320;

    private const int GgufMergeCount = 247_587;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static bool UsesQualifiedGgufManifest(byte[] manifest)
    {
        using JsonDocument document = JsonDocument.Parse(manifest);

        JsonElement root = document.RootElement;

        JsonElement config = root.GetProperty("config");

        JsonElement firstShard = root.GetProperty("layers")[0];

        return root.GetProperty("runner").GetString() == "llamacpp"
            && root.GetProperty("format").GetString() == "gguf"
            && config.GetProperty("digest").GetString() == $"sha256:{GgufConfigDigest}"
            && config.GetProperty("size").GetInt32() == 181
            && firstShard.GetProperty("mediaType").GetString() == "application/vnd.ollama.image.model"
            && firstShard.GetProperty("digest").GetString() == $"sha256:{GgufFirstShardDigest}"
            && firstShard.GetProperty("size").GetInt32() == GgufFirstShardLength;
    }

    private static InferenceTextCounter? LoadGguf(string blobs)
    {
        if (ReadPinned(Path.Combine(blobs, $"sha256-{GgufConfigDigest}"), 181, GgufConfigDigest) is not { } configBytes
            || SecureFileReader.TryOpenRegularFile(Path.Combine(blobs, $"sha256-{GgufFirstShardDigest}"),
                expectedIdentity: null, out FileStream? stream, out _) != SecureFileOpenStatus.Success)
        {
            return null;
        }

        byte[] metadata;

        using (stream)
        {
            if (stream!.Length != GgufFirstShardLength)
            {
                return null;
            }

            metadata = GC.AllocateUninitializedArray<byte>(GgufMetadataLength);

            stream.ReadExactly(metadata);

            if (!SHA256.HashData(metadata).AsSpan().SequenceEqual(Convert.FromHexString(GgufMetadataDigest)))
            {
                return null;
            }
        }

        using JsonDocument config = JsonDocument.Parse(configBytes);

        if (config.RootElement.GetProperty("renderer").GetString() != "qwen3.8"
            || config.RootElement.GetProperty("parser").GetString() != "qwen3.5")
        {
            return null;
        }

        using BinaryReader reader = new(new MemoryStream(metadata, writable: false), StrictUtf8);

        if (reader.ReadUInt32() != 0x46554747 || reader.ReadUInt32() != 3)
        {
            return null;
        }

        // These are the tokenizer array offsets in the authenticated metadata for split zero.
        // Reading the two named arrays avoids parsing general GGUF values or touching tensor bytes.
        reader.BaseStream.Position = 3_313;

        string[] tokens = ReadGgufStringArray(reader, "tokenizer.ggml.tokens", GgufTokenCount);

        reader.BaseStream.Position = 5_850_045;

        string[] mergeRules = ReadGgufStringArray(reader, "tokenizer.ggml.merges", GgufMergeCount);

        using MemoryStream vocabulary = new();

        using (Utf8JsonWriter writer = new(vocabulary))
        {
            writer.WriteStartObject();

            // Control, user-defined, and padding tokens follow the ordinary BPE vocabulary.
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

        // The GGUF pre-tokenizer matches the shared split on ASCII. Count non-ASCII matches
        // from the original bytes without assuming the MLX Unicode normalization applies.
        return new InferenceTextCounter(GgufEncodingId, text => CountText(tokenizer, text, countNonAsciiByBytes: true));
    }

    internal static string[] ReadGgufStringArray(BinaryReader reader, string expectedKey, int expectedCount)
    {
        if (ReadGgufString(reader) != expectedKey || reader.ReadUInt32() != 9 || reader.ReadUInt32() != 8
            || expectedCount is < 0 or > GgufTokenCount || reader.ReadUInt64() != (ulong)expectedCount)
        {
            throw new InvalidDataException("Unexpected GGUF tokenizer array.");
        }

        string[] entries = new string[expectedCount];

        for (int i = 0; i < entries.Length; i++)
        {
            entries[i] = ReadGgufString(reader);
        }

        return entries;
    }

    private static string ReadGgufString(BinaryReader reader)
    {
        ulong length = reader.ReadUInt64();

        if (length > 257)
        {
            throw new InvalidDataException("Oversized GGUF tokenizer string.");
        }

        Span<byte> bytes = stackalloc byte[(int)length];

        reader.BaseStream.ReadExactly(bytes);

        return StrictUtf8.GetString(bytes);
    }
}
