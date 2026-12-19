using RetroDownfall.Arcanum.Api.Intelligence;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class OllamaOrnithGgufTokenizerTests
{
    [Theory]
    [InlineData("0.40.21", false)]
    [InlineData("0.40.22", true)]
    [InlineData("0.40.23", true)]
    [InlineData("0.40.24", true)]
    [InlineData("0.40.25", false)]
    public void Ornith_gguf_requires_the_qualified_renderer_version(string version, bool supported)
    {
        Assert.Equal(supported, OllamaQwenTokenizer.SupportsRuntimeVersion(OllamaQwenTokenizer.OrnithGgufManifestDigest, version));
    }

    [SkippableFact]
    public void Authenticated_ornith_gguf_counter_covers_native_tokenizer_measurements()
    {
        Skip.IfNot(global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_GGUF") == "1",
            "Set ARCANUM_TEST_OLLAMA_GGUF=1 to check the installed GGUF metadata.");

        string blobs = Path.Combine(ModelStoreRoot(), "blobs");

        InferenceTextCounter counter = Assert.IsType<InferenceTextCounter>(OllamaQwenTokenizer.LoadOrnithGguf(blobs));

        // Native llama.cpp 467be7e23 (installed Ollama app) loaded this artifact's GGUF
        // metadata with zero tensors and vocab_only=true. No Ollama request or weights were used.
        Assert.Equal(2, counter.CountTokens("hello world"));
        Assert.Equal(18, counter.CountTokens("public static string JoinItems(IEnumerable<string> items) => string.Join(\", \", items);\n"));
        Assert.Equal(22, counter.CountTokens("    cursor.movePosition(QTextCursor.MoveOperation.PreviousWord, QTextCursor.MoveMode.KeepAnchor)\n"));
        Assert.True(counter.CountTokens("e\u0301 café 😀") >= 4);
    }

    [SkippableFact]
    public void Installed_tag_requires_the_exact_loaded_digest_and_pinned_manifest()
    {
        Skip.IfNot(global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_GGUF") == "1",
            "Set ARCANUM_TEST_OLLAMA_GGUF=1 to check the installed GGUF metadata.");

        const string model = "ornith1.5:122b";

        string root = ModelStoreRoot();

        string manifest = File.ReadAllText(Path.Combine(root, "manifests-v2", "ollama.com", "library", "ornith1.5", "122b"));

        Assert.True(OllamaQwenTokenizer.UsesQualifiedOrnithGgufManifest(System.Text.Encoding.UTF8.GetBytes(manifest)));

        Assert.False(OllamaQwenTokenizer.UsesQualifiedOrnithGgufManifest(System.Text.Encoding.UTF8.GetBytes(
            manifest.Replace("102380498912", "102380498911", StringComparison.Ordinal))));

        OllamaQwenTokenizer tokenizer = new();

        Assert.Equal(OllamaQwenTokenizer.OrnithGgufManifestDigest, tokenizer.FindQualifiedManifestDigest(model));

        Assert.Null(tokenizer.TryResolve(model, new string('0', 64)));

        Assert.NotNull(tokenizer.TryResolve(model, OllamaQwenTokenizer.OrnithGgufManifestDigest));
    }

    [Fact]
    public void Missing_artifacts_never_establish_a_counter()
    {
        Assert.Null(OllamaQwenTokenizer.LoadOrnithGguf(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
    }

    [SkippableFact]
    public void Invalid_config_length_or_metadata_digest_never_establish_a_counter()
    {
        Skip.IfNot(global::System.Environment.GetEnvironmentVariable("ARCANUM_TEST_OLLAMA_GGUF") == "1",
            "Set ARCANUM_TEST_OLLAMA_GGUF=1 to check the installed GGUF metadata.");

        const string config = """{"model_format":"gguf","model_family":"qwen35moe","model_families":["qwen35moe"],"model_type":"125B","file_type":"unknown","architecture":"amd64","os":"linux","config":{"format":"gguf","architecture":"qwen35moe","parameters":"125B","size":"102B"},"descriptor":{"created":"2026-10-20T01:10:00.000Z"},"rootfs":{"type":"layers","diff_ids":["sha256:93335cdb8ddf658ad1891a41b13e7b0d91c4590e1a9a3d5b8d4f2fce1eff1f5c","sha256:dba9e757964f42ed362e94bede671d9dd4639e832913dd83588527ba281734a7"]}}""";

        string directory = Path.Combine(Path.GetTempPath(), "arcanum-ornith-gguf-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(directory);

        try
        {
            string configPath = Path.Combine(directory, "sha256-b06542afef365e6d5d3826dcfe5285d7ef6561ff151e895a7eb93d0e99c2660f");

            string modelPath = Path.Combine(directory, "sha256-93335cdb8ddf658ad1891a41b13e7b0d91c4590e1a9a3d5b8d4f2fce1eff1f5c");

            File.WriteAllText(configPath, config);

            using FileStream model = new(modelPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);

            model.SetLength(1);

            Assert.Null(OllamaQwenTokenizer.LoadOrnithGguf(directory));

            // SetLength creates a sparse temporary file; its all-zero prefix is not the pinned metadata.
            model.SetLength(102_380_498_912);

            Assert.Null(OllamaQwenTokenizer.LoadOrnithGguf(directory));

            string original = Path.Combine(ModelStoreRoot(), "blobs", "sha256-93335cdb8ddf658ad1891a41b13e7b0d91c4590e1a9a3d5b8d4f2fce1eff1f5c");

            using FileStream source = File.OpenRead(original);

            byte[] prefix = new byte[10_942_968];

            source.ReadExactly(prefix);

            model.Position = 0;

            model.Write(prefix);

            model.Flush();

            Assert.NotNull(OllamaQwenTokenizer.LoadOrnithGguf(directory));

            File.WriteAllText(configPath, config + " ");

            Assert.Null(OllamaQwenTokenizer.LoadOrnithGguf(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string ModelStoreRoot()
    {
        string? configured = global::System.Environment.GetEnvironmentVariable("OLLAMA_MODELS");

        if (string.IsNullOrWhiteSpace(configured))
        {
            return Path.Combine(global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.UserProfile), ".ollama", "models");
        }

        Assert.True(Path.IsPathFullyQualified(configured), "OLLAMA_MODELS must be an absolute path.");

        return configured;
    }
}
