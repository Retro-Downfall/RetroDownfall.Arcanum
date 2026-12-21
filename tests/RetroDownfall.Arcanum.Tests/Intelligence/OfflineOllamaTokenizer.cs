using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

// Exercise profile selection, history and budgets without a model store or runtime.
// These counts are deterministic test inputs, never measurements of a model's vocabulary.
internal sealed class OfflineOllamaTokenizer(string tag, string digest, string tokenizerId) : IOllamaTokenizerCatalog
{
    private static readonly Lazy<InferenceTextCounter> Embedded = new(() => new(InferenceTokenizerResolver.DefaultEncodingName));

    private readonly InferenceTextCounter _counter = new(tokenizerId, Count);

    internal static InferenceTokenizerResolver Create(string model, string digest, string tokenizerId) =>
        new(NullLogger<InferenceTokenizerResolver>.Instance, new OfflineOllamaTokenizer(model, digest, tokenizerId));

    public string? FindQualifiedManifestDigest(string model) => model == tag ? digest : null;

    public InferenceTextCounter? TryResolve(string model, string expectedDigest) =>
        model == tag && digest == expectedDigest ? _counter : null;

    private static int Count(string text) => text.AsSpan().ContainsAnyExceptInRange('0', '9')
        ? Embedded.Value.CountTokens(text)
        : text.Length;
}
