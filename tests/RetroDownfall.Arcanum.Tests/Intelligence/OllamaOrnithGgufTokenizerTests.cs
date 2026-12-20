using System.Text;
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

    // Only the manifest descriptors are needed to exercise the GGUF profile's pinned layout.
    private const string Manifest = """
        {
          "schemaVersion":2,
          "mediaType":"application/vnd.docker.distribution.manifest.v2+json",
          "config":{
            "mediaType":"application/vnd.docker.container.image.v1+json",
            "digest":"sha256:b06542afef365e6d5d3826dcfe5285d7ef6561ff151e895a7eb93d0e99c2660f",
            "size":487
          },
          "layers":[
            {
              "mediaType":"application/vnd.ollama.image.model",
              "digest":"sha256:93335cdb8ddf658ad1891a41b13e7b0d91c4590e1a9a3d5b8d4f2fce1eff1f5c",
              "size":102380498912
            },
            {
              "mediaType":"application/vnd.ollama.image.projector",
              "digest":"sha256:dba9e757964f42ed362e94bede671d9dd4639e832913dd83588527ba281734a7",
              "size":912263200
            }
          ]
        }
        """;

    [Theory]
    [InlineData("schemaVersion\":2", "schemaVersion\":1")]
    [InlineData("sha256:b065", "sha256:b066")]
    [InlineData("487", "486")]
    [InlineData("sha256:9333", "sha256:9334")]
    [InlineData("102380498912", "102380498911")]
    [InlineData("sha256:dba9", "sha256:dba8")]
    [InlineData("912263200", "912263201")]
    [InlineData("image.projector", "image.model")]
    public void Gguf_manifest_requires_the_expected_config_and_both_descriptors(string field, string changed)
    {
        Assert.True(OllamaQwenTokenizer.UsesQualifiedOrnithGgufManifest(Encoding.UTF8.GetBytes(Manifest)));

        string altered = Manifest.Replace(field, changed, StringComparison.Ordinal);

        Assert.False(OllamaQwenTokenizer.UsesQualifiedOrnithGgufManifest(Encoding.UTF8.GetBytes(altered)));
    }

    [Fact]
    public void Missing_artifacts_never_establish_a_counter()
    {
        Assert.Null(OllamaQwenTokenizer.LoadOrnithGguf(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void Truncated_blob_or_changed_config_cannot_establish_a_counter()
    {
        const string config = """{"model_format":"gguf","model_family":"qwen35moe","model_families":["qwen35moe"],"model_type":"125B","file_type":"unknown","architecture":"amd64","os":"linux","config":{"format":"gguf","architecture":"qwen35moe","parameters":"125B","size":"102B"},"descriptor":{"created":"2026-10-20T01:10:00.000Z"},"rootfs":{"type":"layers","diff_ids":["sha256:93335cdb8ddf658ad1891a41b13e7b0d91c4590e1a9a3d5b8d4f2fce1eff1f5c","sha256:dba9e757964f42ed362e94bede671d9dd4639e832913dd83588527ba281734a7"]}}""";

        string directory = Directory.CreateTempSubdirectory("arcanum-gguf-").FullName;

        try
        {
            string configPath = Path.Combine(directory, "sha256-b06542afef365e6d5d3826dcfe5285d7ef6561ff151e895a7eb93d0e99c2660f");

            string modelPath = Path.Combine(directory, "sha256-93335cdb8ddf658ad1891a41b13e7b0d91c4590e1a9a3d5b8d4f2fce1eff1f5c");

            File.WriteAllText(configPath, config);

            File.WriteAllBytes(modelPath, "GGUF"u8.ToArray());

            Assert.Null(OllamaQwenTokenizer.LoadOrnithGguf(directory));

            File.WriteAllText(configPath, config.Replace("amd64", "arm64", StringComparison.Ordinal));

            Assert.Null(OllamaQwenTokenizer.LoadOrnithGguf(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
