using System.Security.Cryptography;
using System.Text;
using Microsoft.ML.Tokenizers;
using RetroDownfall.Arcanum.Api.Intelligence;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

[Collection("ProcessEnvironment")]
[Trait("Suite", "Dci")]
public sealed class OllamaQwenTokenizerManifestTests
{
    private const string Model = "local-fixtures/unrelated-name:local-tag";

    private const string OrnithDigest = "f0df8c3e9efc1c5a583b03d4885a55a9695fef5a96e5eebca1e6abeb65ae3e0a";

    private const string ChildMediaType = "application/vnd.docker.distribution.manifest.v2+json";

    private const string DirectManifest = """
        {"schemaVersion":2,"mediaType":"application/vnd.docker.distribution.manifest.v2+json","runner":"mlx","format":"safetensors","layers":[
          {"name":"tokenizer.json","mediaType":"application/vnd.ollama.image.json","digest":"sha256:0997f410c57a1f4e53b09e4be8f4a172d90edd9564368fb0847030937229b9f3"},
          {"name":"tokenizer_config.json","mediaType":"application/vnd.ollama.image.json","digest":"sha256:b11349aafa7cdc6a320767cf7ceb29ed82f7eda5d65e8e0819e76f0ce947bf27"},
          {"mediaType":"application/vnd.ollama.image.template","digest":"sha256:b507b9c2f6ca642bffcd06665ea7c91f235fd32daeefdf875a0f938db05fb315"}
        ]}
        """;

    [SkippableFact]
    public void SelectsTheAuthenticatedMlxChildOfAManifestList()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating synthetic Ollama tag symlinks requires a Windows developer setting.");

        using ModelStore store = new();

        string child = store.AddBlob(DirectManifest);

        string parent = store.AddBlob(ListManifest(
            Descriptor(new string('0', 64), runner: "llamacpp", format: "gguf"), Descriptor(child)));

        store.SetTag(parent);

        OllamaQwenTokenizer tokenizer = new();

        Assert.Equal(child, tokenizer.FindQualifiedManifestDigest(Model));

        Assert.Null(tokenizer.TryResolve(Model, parent));

        // The authenticated child alone supplies no vocabulary.
        Assert.Null(tokenizer.TryResolve(Model, child));
    }

    [SkippableFact]
    public void DirectMlxManifestStillQualifies()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating synthetic Ollama tag symlinks requires a Windows developer setting.");

        using ModelStore store = new();

        string child = store.AddBlob(DirectManifest);

        store.SetTag(child);

        Assert.Equal(child, new OllamaQwenTokenizer().FindQualifiedManifestDigest(Model));
    }

    [SkippableTheory]
    [InlineData("parent-content")]
    [InlineData("child-content")]
    [InlineData("child-symlink")]
    [InlineData("duplicate-mlx")]
    [InlineData("duplicate-descriptor-field")]
    [InlineData("conflicting-child-runner")]
    [InlineData("malformed-descriptor")]
    [InlineData("invalid-digest")]
    [InlineData("descriptor-size")]
    [InlineData("descriptor-media-type")]
    [InlineData("child-format")]
    [InlineData("list-schema")]
    public void RejectsAListWithoutOneAuthenticatedMatchingChild(string defect)
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating synthetic Ollama tag symlinks requires a Windows developer setting.");

        using ModelStore store = new();

        string child = store.AddBlob(defect == "child-format" ? DirectManifest.Replace("safetensors", "gguf") : DirectManifest);

        string descriptor = defect switch
        {
            "invalid-digest" => Descriptor(child.ToUpperInvariant()),
            "descriptor-size" => Descriptor(child, size: 1),
            "descriptor-media-type" => Descriptor(child, mediaType: "application/json"),
            _ => Descriptor(child),
        };

        string content = defect switch
        {
            "duplicate-mlx" => ListManifest(descriptor, descriptor),
            "duplicate-descriptor-field" => ListManifest(descriptor.Replace("\"runner\":\"mlx\"", "\"runner\":\"llamacpp\",\"runner\":\"mlx\"")),
            "conflicting-child-runner" => ListManifest(descriptor, Descriptor(child, runner: "llamacpp", format: "gguf")),
            "malformed-descriptor" => ListManifest(descriptor, "null"),
            "list-schema" => ListManifest(descriptor).Replace("\"schemaVersion\":2", "\"schemaVersion\":1"),
            _ => ListManifest(descriptor),
        };

        string parent = store.AddBlob(content);

        store.SetTag(parent);

        if (defect == "parent-content")
        {
            File.AppendAllText(store.BlobPath(parent), " ");
        }
        else if (defect == "child-content")
        {
            File.AppendAllText(store.BlobPath(child), " ");
        }
        else if (defect == "child-symlink")
        {
            string relocated = store.BlobPath(child) + ".relocated";

            File.Move(store.BlobPath(child), relocated);

            File.CreateSymbolicLink(store.BlobPath(child), relocated);
        }

        Assert.Null(new OllamaQwenTokenizer().FindQualifiedManifestDigest(Model));
    }

    [SkippableFact]
    public void HfTagRequiresExactPathAndAuthenticatesTheTarget()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating synthetic Ollama tag symlinks requires a Windows developer setting.");

        using ModelStore store = new();

        string digest = store.AddBlob(DirectManifest);

        store.SetHfTag(digest);

        const string model = "hf.co/fixture-org/Sample-GGUF:Q6_K";

        Assert.Equal(digest, new OllamaQwenTokenizer().FindQualifiedManifestDigest(model));
        Assert.Null(new OllamaQwenTokenizer().FindQualifiedManifestDigest("hf.co/fixture-org/sample-gguf:Q6_K"));
        Assert.Null(new OllamaQwenTokenizer().FindQualifiedManifestDigest("hf.co/fixture-org/Sample-GGUF:q6_k"));
        Assert.Null(new OllamaQwenTokenizer().FindQualifiedManifestDigest("other.example/fixture-org/Sample-GGUF:Q6_K"));
        Assert.Null(new OllamaQwenTokenizer().FindQualifiedManifestDigest("hf.co/../fixture-org/Sample-GGUF:Q6_K"));
        Assert.Null(new OllamaQwenTokenizer().FindQualifiedManifestDigest("hf.co/fixture-org/Sample-GGUF/extra:Q6_K"));

        File.AppendAllText(store.BlobPath(digest), " ");

        Assert.Null(new OllamaQwenTokenizer().FindQualifiedManifestDigest(model));
    }

    [SkippableFact]
    public void HfTagRejectsSymlinkedNamespace()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating synthetic Ollama tag symlinks requires a Windows developer setting.");

        using ModelStore store = new();

        string digest = store.AddBlob(DirectManifest);

        store.SetHfTag(digest);

        store.SymlinkHfNamespace();

        Assert.Null(new OllamaQwenTokenizer().FindQualifiedManifestDigest("hf.co/fixture-org/Sample-GGUF:Q6_K"));
    }

    [Fact]
    public void Mlx_profile_requires_its_qualified_renderer_version()
    {
        Assert.True(OllamaQwenTokenizer.SupportsRuntimeVersion(OrnithDigest, "0.40.21"));

        Assert.False(OllamaQwenTokenizer.SupportsRuntimeVersion(OrnithDigest, "0.40.22"));
    }

    [Fact]
    public void Pretokenization_respects_digits_normalization_and_scalar_boundaries()
    {
        // The small vocabulary makes a forbidden merge visible. The first UTF-8 byte
        // of each supplementary scalar maps to ð. Only one span can merge a with ð.
        using MemoryStream vocabulary = new("""
            {"a":0,"1":1,"2":2,"ð":3,"Ĳ":4,"Ģ":5,"Ŀ":6,"Ł":7,"ł":8,"ħ":9,"»":10,"ĺ":11,"Ã":12,"©":13,"að":14,"12":15,"Ã©":16}
            """u8.ToArray());

        using MemoryStream merges = new("#version: 0.2\na ð\n1 2\nÃ ©\n"u8.ToArray());

        BpeTokenizer tokenizer = BpeTokenizer.Create(vocabulary, merges);

        int Count(string text) => OllamaQwenTokenizer.CountText(tokenizer, text);

        Assert.Equal(2, Count("12"));

        Assert.Equal(1, Count("é"));

        Assert.Equal(Count("é"), Count("e\u0301"));

        Assert.Equal(Encoding.UTF8.GetByteCount("é"), OllamaQwenTokenizer.CountText(tokenizer, "é", countNonAsciiByBytes: true));

        // Letters and combining marks share the preceding letter's span.
        foreach (string value in new[] { "a\U00010400", "a\U0001D17B" })
        {
            Assert.Equal(Encoding.UTF8.GetByteCount(value) - 1, Count(value));
        }

        // Numbers and symbols start separate spans. Malformed text falls back to bytes.
        foreach (string value in new[] { "a\U0001D7E0", "a😀", new string('\ud800', 1) })
        {
            Assert.Equal(Encoding.UTF8.GetByteCount(value), Count(value));
        }
    }

    private static string ListManifest(params string[] descriptors) =>
        $$"""{"schemaVersion":2,"mediaType":"application/vnd.ollama.manifest.list.v2+json","manifests":[{{string.Join(",", descriptors)}}]}""";

    private static string Descriptor(
        string digest,
        string runner = "mlx",
        string format = "safetensors",
        string mediaType = ChildMediaType,
        int? size = null)
    {
        string sizeProperty = size.HasValue ? $",\"size\":{size}" : "";

        return $$"""{"mediaType":"{{mediaType}}","digest":"sha256:{{digest}}","runner":"{{runner}}","format":"{{format}}"{{sizeProperty}}}""";
    }

    private sealed class ModelStore : IDisposable
    {
        private const string ModelRootEnvironment = "OLLAMA_MODELS";

        private readonly string? _previousRoot = global::System.Environment.GetEnvironmentVariable(ModelRootEnvironment);

        private readonly string _root = Directory.CreateTempSubdirectory("arcanum-ollama-manifests-").FullName;

        public ModelStore()
        {
            Directory.CreateDirectory(Path.Combine(_root, "blobs"));

            Directory.CreateDirectory(Path.Combine(_root, "manifests-v2", "ollama.com", "local-fixtures", "unrelated-name"));

            global::System.Environment.SetEnvironmentVariable(ModelRootEnvironment, _root);
        }

        public string AddBlob(string content)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(content);

            string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));

            File.WriteAllBytes(BlobPath(digest), bytes);

            return digest;
        }

        public string BlobPath(string digest) => Path.Combine(_root, "blobs", $"sha256-{digest}");

        public void SetTag(string digest) => File.CreateSymbolicLink(
            Path.Combine(_root, "manifests-v2", "ollama.com", "local-fixtures", "unrelated-name", "local-tag"), BlobPath(digest));

        public void SetHfTag(string digest)
        {
            string modelDirectory = Path.Combine(_root, "manifests-v2", "hf.co", "fixture-org", "Sample-GGUF");

            Directory.CreateDirectory(modelDirectory);

            File.CreateSymbolicLink(Path.Combine(modelDirectory, "Q6_K"), BlobPath(digest));
        }

        public void SymlinkHfNamespace()
        {
            string registry = Path.Combine(_root, "manifests-v2", "hf.co");
            string namespacePath = Path.Combine(registry, "fixture-org");
            string moved = Path.Combine(_root, "relocated-namespace");

            Directory.Move(namespacePath, moved);
            Directory.CreateSymbolicLink(namespacePath, moved);
        }

        public void Dispose()
        {
            global::System.Environment.SetEnvironmentVariable(ModelRootEnvironment, _previousRoot);

            Directory.Delete(_root, recursive: true);
        }
    }
}
