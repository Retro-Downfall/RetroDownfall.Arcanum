using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.Tokenizers;
using RetroDownfall.Arcanum.Infrastructure.Security;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>Counts text using the pinned Qwen BPE vocabulary and merge order in an installed Ollama bundle.</summary>
internal sealed partial class OllamaQwenTokenizer : IOllamaTokenizerCatalog
{
    internal const string EncodingId = "qwen3.8-flash-next";

    private const string TokenizerDigest = "0997f410c57a1f4e53b09e4be8f4a172d90edd9564368fb0847030937229b9f3";

    private const string TokenizerConfigDigest = "b11349aafa7cdc6a320767cf7ceb29ed82f7eda5d65e8e0819e76f0ce947bf27";

    private const string PromptTemplateDigest = "b507b9c2f6ca642bffcd06665ea7c91f235fd32daeefdf875a0f938db05fb315";

    private const string ManifestListMediaType = "application/vnd.ollama.manifest.list.v2+json";

    private const string ManifestMediaType = "application/vnd.docker.distribution.manifest.v2+json";

    private const int ManifestMaxBytes = 1_048_576;

    private const int TokenizerLength = 12_809_320;

    private static readonly char[] ByteAlphabet = CreateByteAlphabet();

    private static readonly JsonDocumentOptions ManifestJsonOptions = new() { AllowDuplicateProperties = false };

    private readonly object _loadLock = new();

    private readonly Dictionary<string, InferenceTextCounter> _counters = new(StringComparer.Ordinal);

    private ManifestProfile? _lastManifest;

    public string? FindQualifiedManifestDigest(string model) => FindQualifiedManifest(model)?.Digest;

    internal static bool SupportsRuntimeVersion(string digest, string version) => digest switch
    {
        OrnithGgufManifestDigest => version is "0.40.22" or "0.40.23" or "0.40.24",
        GgufManifestDigest => version is "0.40.21" or "0.40.23" or "0.40.25",
        OrnithManifestDigest => version == "0.40.21",
        Qwen4ManifestDigest => version == "0.40.25",
        _ => true,
    };

    public InferenceTextCounter? TryResolve(string model, string expectedDigest)
    {
        if (FindQualifiedManifest(model) is not { } manifest || manifest.Digest != expectedDigest)
        {
            return null;
        }

        lock (_loadLock)
        {
            if (_counters.TryGetValue(manifest.TokenizerId, out InferenceTextCounter? loaded))
            {
                return loaded;
            }

            try
            {
                string blobs = Path.GetDirectoryName(manifest.TagManifestPath)!;

                InferenceTextCounter? counter = manifest.TokenizerId switch
                {
                    GgufEncodingId => LoadGguf(blobs),
                    OrnithEncodingId => LoadOrnith(blobs),
                    Qwen4EncodingId => LoadQwen4(blobs),
                    OrnithGgufEncodingId => LoadOrnithGguf(blobs),
                    _ => Load(blobs),
                };

                if (counter is not null)
                {
                    _counters.Add(counter.TokenizerId, counter);
                }

                return counter;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
                or ArgumentException or JsonException or InvalidOperationException or KeyNotFoundException)
            {
                return null;
            }
        }
    }

    private static FileInfo? FindManifest(string model)
    {
        if (!TryParseTag(model, out string registryName, out string modelNamespace, out string modelName, out string tag))
        {
            return null;
        }

        string? root = Environment.GetEnvironmentVariable("OLLAMA_MODELS");

        if (string.IsNullOrWhiteSpace(root))
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            if (userProfile.Length == 0)
            {
                return null;
            }

            root = Path.Combine(userProfile, ".ollama", "models");
        }

        if (!Path.IsPathFullyQualified(root))
        {
            return null;
        }

        try
        {
            string blobs = Path.GetFullPath(Path.Combine(root, "blobs"));

            string manifests = Path.Combine(root, "manifests-v2");

            string registry = Path.Combine(manifests, registryName);

            string modelDirectory = Path.Combine(registry, modelNamespace, modelName);

            string name = Path.Combine(modelDirectory, tag);

            if (registryName == "hf.co"
                && (!IsExactDirectory(manifests, registryName)
                    || !IsExactDirectory(registry, modelNamespace)
                    || !IsExactDirectory(Path.Combine(registry, modelNamespace), modelName)
                    || !HasExactEntry(modelDirectory, tag)))
            {
                return null;
            }

            if (File.ResolveLinkTarget(name, returnFinalTarget: false) is FileInfo manifest
                && manifest.DirectoryName == blobs
                && manifest.Name.StartsWith("sha256-", StringComparison.Ordinal)
                && IsSha256Digest(manifest.Name.AsSpan(7))
                && manifest.Exists
                && (manifest.Name.AsSpan(7).Equals(GgufManifestDigest, StringComparison.Ordinal)
                    ? HasExactEntry(registry, modelNamespace)
                        && HasExactEntry(Path.Combine(registry, modelNamespace), modelName)
                        && HasExactEntry(modelDirectory, tag)
                    : registryName == "hf.co" || model.All(static c => !char.IsAsciiLetterUpper(c))))
            {
                return manifest;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        return null;
    }

    private static bool HasExactEntry(string directory, string name) =>
        Directory.EnumerateFileSystemEntries(directory, name)
            .Any(path => string.Equals(Path.GetFileName(path), name, StringComparison.Ordinal));

    private static bool IsExactDirectory(string parent, string name)
    {
        string path = Path.Combine(parent, name);

        return HasExactEntry(parent, name)
            && (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
    }

    private ManifestProfile? FindQualifiedManifest(string model)
    {
        if (FindManifest(model) is not { } manifest)
        {
            return null;
        }

        if (Volatile.Read(ref _lastManifest) is { } cached && cached.TagManifestPath == manifest.FullName)
        {
            return cached;
        }

        lock (_loadLock)
        {
            if (_lastManifest is { } resolved && resolved.TagManifestPath == manifest.FullName)
            {
                return resolved;
            }

            try
            {
                string digest = manifest.Name[7..];

                if (ReadPinned(manifest.FullName, ManifestMaxBytes, digest) is not { } manifestBytes)
                {
                    return null;
                }

                ManifestProfile? profile = digest == GgufManifestDigest
                    ? UsesQualifiedGgufManifest(manifestBytes) ? new(manifest.FullName, digest, GgufEncodingId) : null
                    : digest == OrnithGgufManifestDigest
                        ? UsesQualifiedOrnithGgufManifest(manifestBytes) ? new(manifest.FullName, digest, OrnithGgufEncodingId) : null
                    : ReadMlxManifest(manifest, digest, manifestBytes);

                if (profile is not null)
                {
                    Volatile.Write(ref _lastManifest, profile);
                }

                return profile;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or ArgumentException or JsonException or InvalidOperationException or KeyNotFoundException)
            {
                return null;
            }
        }
    }

    private static ManifestProfile? ReadMlxManifest(FileInfo manifest, string digest, byte[] manifestBytes)
    {
        using JsonDocument document = JsonDocument.Parse(manifestBytes, ManifestJsonOptions);

        JsonElement root = document.RootElement;

        if (root.GetProperty("mediaType").GetString() != ManifestListMediaType)
        {
            return QualifyMlxManifest(manifest.FullName, digest, root);
        }

        if (!IsManifestVersionTwo(root)
            || FindMlxDescriptor(root.GetProperty("manifests")) is not { } descriptor
            || ReadPinned(Path.Combine(manifest.DirectoryName!, $"sha256-{descriptor.Digest}"),
                descriptor.Length ?? ManifestMaxBytes, descriptor.Digest) is not { } childBytes
            || descriptor.Length is int declaredLength && childBytes.Length != declaredLength)
        {
            return null;
        }

        using JsonDocument child = JsonDocument.Parse(childBytes, ManifestJsonOptions);

        // The management API reports the digest of the selected child manifest.
        return IsManifestVersionTwo(child.RootElement)
            ? QualifyMlxManifest(manifest.FullName, descriptor.Digest, child.RootElement)
            : null;
    }

    private static MlxDescriptor? FindMlxDescriptor(JsonElement manifests)
    {
        MlxDescriptor? match = null;

        HashSet<string> digests = new(StringComparer.Ordinal);

        foreach (JsonElement descriptor in manifests.EnumerateArray())
        {
            string? digest = descriptor.GetProperty("digest").GetString();

            string? runner = descriptor.GetProperty("runner").GetString();

            string? format = descriptor.GetProperty("format").GetString();

            if (digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal) || !IsSha256Digest(digest.AsSpan(7))
                || string.IsNullOrWhiteSpace(runner) || string.IsNullOrWhiteSpace(format)
                || descriptor.GetProperty("mediaType").GetString() != ManifestMediaType || !digests.Add(digest))
            {
                return null;
            }

            int? length = null;

            if (descriptor.TryGetProperty("size", out JsonElement size))
            {
                if (!size.TryGetInt32(out int value) || value <= 0)
                {
                    return null;
                }

                length = value;
            }

            if (runner != "mlx" || format != "safetensors")
            {
                continue;
            }

            if (match is not null || length is > ManifestMaxBytes)
            {
                return null;
            }

            match = new(digest[7..], length);
        }

        return match;
    }

    private static bool IsManifestVersionTwo(JsonElement root) =>
        root.GetProperty("schemaVersion").TryGetInt32(out int version) && version == 2;

    private static bool IsSha256Digest(ReadOnlySpan<char> digest) =>
        digest.Length == 64 && !digest.ContainsAnyExcept("0123456789abcdef");

    private static bool TryParseTag(string model, out string registryName, out string modelNamespace, out string modelName, out string tag)
    {
        string[] path = model.Split('/');

        string[] name = path[^1].Split(':');

        registryName = path.Length == 3 ? path[0] : "ollama.com";

        modelNamespace = path.Length >= 2 ? path[^2] : "library";

        modelName = name[0];

        tag = name.Length == 2 ? name[1] : "latest";

        return path.Length <= 3 && (path.Length != 3 || registryName is "ollama.com" or "hf.co")
            && !(path.Length != 3 && path[0] == "hf.co")
            && name.Length <= 2 && IsModelSegment(modelNamespace) && IsModelSegment(modelName) && IsModelSegment(tag);
    }

    private static bool IsModelSegment(string segment) =>
        segment.Length is > 0 and <= 128
        && char.IsAsciiLetterOrDigit(segment[0])
        && segment.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static ManifestProfile? QualifyMlxManifest(string path, string digest, JsonElement root)
    {
        if (root.GetProperty("mediaType").GetString() != ManifestMediaType
            || root.GetProperty("runner").GetString() != "mlx"
            || root.GetProperty("format").GetString() != "safetensors")
        {
            return null;
        }

        if (digest == Qwen4ManifestDigest)
            return UsesQualifiedQwen4Manifest(root) ? new(path, digest, Qwen4EncodingId) : null;

        if (digest == OrnithManifestDigest)
        {
            return UsesQualifiedOrnithManifest(root) ? new(path, digest, OrnithEncodingId) : null;
        }

        return UsesQualifiedMlxLayers(root, TokenizerDigest, TokenizerConfigDigest, PromptTemplateDigest)
            ? new(path, digest, EncodingId) : null;
    }

    private static bool UsesQualifiedMlxLayers(
        JsonElement root, string tokenizerDigest, string tokenizerConfigDigest, string? promptTemplateDigest)
    {
        bool tokenizer = false;

        bool tokenizerConfig = false;

        bool promptTemplate = false;

        foreach (JsonElement layer in root.GetProperty("layers").EnumerateArray())
        {
            string? name = layer.TryGetProperty("name", out JsonElement nameProperty) ? nameProperty.GetString() : null;

            string? mediaType = layer.GetProperty("mediaType").GetString();

            string? digest = layer.GetProperty("digest").GetString();

            if (name == "tokenizer.json")
            {
                if (tokenizer || mediaType != "application/vnd.ollama.image.json" || digest != $"sha256:{tokenizerDigest}")
                {
                    return false;
                }

                tokenizer = true;
            }

            if (name == "tokenizer_config.json")
            {
                if (tokenizerConfig || mediaType != "application/vnd.ollama.image.json" || digest != $"sha256:{tokenizerConfigDigest}")
                {
                    return false;
                }

                tokenizerConfig = true;
            }

            if (mediaType == "application/vnd.ollama.image.template")
            {
                if (promptTemplate || promptTemplateDigest is null || digest != $"sha256:{promptTemplateDigest}")
                {
                    return false;
                }

                promptTemplate = true;
            }

            if (name == "chat_template.jinja" || mediaType == "application/vnd.ollama.image.system")
            {
                return false;
            }
        }

        return tokenizer && tokenizerConfig && (promptTemplateDigest is null || promptTemplate);
    }

    private static InferenceTextCounter? Load(string blobs)
    {
        if (ReadPinned(Path.Combine(blobs, $"sha256-{TokenizerConfigDigest}"), 65_536, TokenizerConfigDigest) is null
            || ReadPinned(Path.Combine(blobs, $"sha256-{PromptTemplateDigest}"), 256, PromptTemplateDigest) is null
            || ReadPinned(Path.Combine(blobs, $"sha256-{TokenizerDigest}"), TokenizerLength, TokenizerDigest)
                is not { Length: TokenizerLength } bytes)
        {
            return null;
        }

        return LoadJsonTokenizer(EncodingId, bytes);
    }

    private static InferenceTextCounter LoadJsonTokenizer(string tokenizerId, byte[] bytes)
    {
        using JsonDocument document = JsonDocument.Parse(bytes);

        JsonElement model = document.RootElement.GetProperty("model");

        using MemoryStream vocabulary = new(Encoding.UTF8.GetBytes(model.GetProperty("vocab").GetRawText()));

        using MemoryStream merges = new();

        using (StreamWriter writer = new(merges, Encoding.UTF8, leaveOpen: true))
        {
            writer.WriteLine("#version: 0.2");

            foreach (JsonElement entry in model.GetProperty("merges").EnumerateArray())
            {
                writer.WriteLine(entry.GetString());
            }
        }

        merges.Position = 0;

        BpeTokenizer tokenizer = BpeTokenizer.Create(vocabulary, merges);

        // The pinned Qwen4 vocabulary uses no normalization. Ordinary BPE without
        // its optional whole-piece shortcut can only overcount those pieces.
        return new InferenceTextCounter(tokenizerId,
            text => CountText(tokenizer, text, countNonAsciiByBytes: tokenizerId == Qwen4EncodingId));
    }

    private static byte[]? ReadPinned(string path, int maxBytes, string digest)
    {
        if (SecureFileReader.TryOpenRegularFile(path, expectedIdentity: null, out FileStream? stream, out _) != SecureFileOpenStatus.Success)
        {
            return null;
        }

        using (stream)
        {
            long length = stream!.Length;

            if (length <= 0 || length > maxBytes)
            {
                return null;
            }

            byte[] bytes = GC.AllocateUninitializedArray<byte>((int)length);

            stream.ReadExactly(bytes);

            return stream.ReadByte() == -1 && SHA256.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(digest))
                ? bytes
                : null;
        }
    }

    internal static int CountText(BpeTokenizer tokenizer, string text, bool countNonAsciiByBytes = false)
    {
        if (!countNonAsciiByBytes)
        {
            try
            {
                text = text.Normalize(NormalizationForm.FormC);
            }
            catch (ArgumentException)
            {
                return Encoding.UTF8.GetByteCount(text);
            }
        }

        string regexInput = text;

        int[]? sourceOffsets = null;

        if (!countNonAsciiByBytes && text.AsSpan().ContainsAnyInRange('\ud800', '\udfff'))
        {
            if (ProjectScalarCategories(text, out sourceOffsets) is not { } projected)
            {
                return Encoding.UTF8.GetByteCount(text);
            }

            regexInput = projected;
        }

        int count = 0;

        foreach (ValueMatch match in Pretokenizer().EnumerateMatches(regexInput))
        {
            ReadOnlySpan<char> span = sourceOffsets is null
                ? text.AsSpan(match.Index, match.Length)
                : text.AsSpan(sourceOffsets[match.Index]..sourceOffsets[match.Index + match.Length]);

            byte[] bytes = Encoding.UTF8.GetBytes(span.ToString());

            if (countNonAsciiByBytes && span.ContainsAnyExceptInRange('\0', '\x7f'))
            {
                count += bytes.Length;

                continue;
            }

            string remapped = string.Create(bytes.Length, bytes, static (destination, source) =>
            {
                for (int i = 0; i < destination.Length; i++)
                {
                    destination[i] = ByteAlphabet[source[i]];
                }
            });

            count += tokenizer.CountTokens(remapped, considerPreTokenization: false, considerNormalization: false);
        }

        return count;
    }

    private static string? ProjectScalarCategories(string text, out int[] sourceOffsets)
    {
        char[] projection = GC.AllocateUninitializedArray<char>(text.Length);

        sourceOffsets = GC.AllocateUninitializedArray<int>(text.Length + 1);

        int source = 0;

        int target = 0;

        while (source < text.Length)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(source), out Rune rune, out int consumed) != OperationStatus.Done)
            {
                return null;
            }

            sourceOffsets[target] = source;

            projection[target++] = rune.IsBmp ? (char)rune.Value : RegexCategoryRepresentative(rune);

            source += consumed;
        }

        sourceOffsets[target] = source;

        return new string(projection, 0, target);
    }

    // The pinned pretokenizer tests L, M, N, whitespace and ASCII literals. One BMP character per
    // scalar preserves those boundaries, including the optional single-character word prefix.
    private static char RegexCategoryRepresentative(Rune rune) => Rune.GetUnicodeCategory(rune) switch
    {
        UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter => '\u4e00',
        UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark => '\u0301',
        UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber => '0',
        _ => Rune.IsWhiteSpace(rune) ? '\u00a0' : '!',
    };

    private static char[] CreateByteAlphabet()
    {
        char[] alphabet = new char[256];

        int extension = 256;

        for (int i = 0; i < alphabet.Length; i++)
        {
            alphabet[i] = (char)(i is >= 33 and <= 126 or >= 161 and <= 172 or >= 174 ? i : extension++);
        }

        return alphabet;
    }

    // The pinned asset uses NFC, then this split, then a byte-level alphabet without a prefix space.
    [GeneratedRegex(@"(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?[\p{L}\p{M}]+|\p{N}| ?[^\s\p{L}\p{M}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Pretokenizer();

    private sealed record ManifestProfile(string TagManifestPath, string Digest, string TokenizerId);

    private sealed record MlxDescriptor(string Digest, int? Length);
}
