using System.Text;
using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Infrastructure.Mcp;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>
/// Attempt-local references into the existing, admitted transcript. No text store, model reasoning,
/// durable handle, or route from a presentation reference back to callback authority.
/// </summary>
internal sealed class MetamagicHistory(bool recent)
{
    private const int MaxPages = 32;

    private const int MaxBytes = 64 * 1024;

    private readonly Dictionary<Guid, Page> _pages = [];

    private sealed record Page(ChatMessage Message, string CallId, NativeReadFileInput Input, string Digest);

    internal void Observe(ToolExecutionPipeline.ConfirmedNativeRead read, ChatMessage result)
    {
        if (_pages.Count >= MaxPages || read.ReceiptId == Guid.Empty || result.Role != ChatRole.Tool
            || result.Contents is not [FunctionResultContent { Result: string text } content]
            || text.Length > MaxBytes || Encoding.UTF8.GetByteCount(text) is < 512 or > MaxBytes) return;

        _pages.TryAdd(read.ReceiptId, new(result, content.CallId, read.Evidence.Input, MetamagicVerifier.Hash(text)));
    }

    // A missing or edited page is never reconstructed from a summary or re-read from disk.
    internal string? Recall(Guid receipt, IReadOnlyList<ChatMessage> messages, bool authorized)
    {
        if (!authorized || !_pages.TryGetValue(receipt, out var page)) return null;

        int index = IndexOf(messages, page.Message);

        if (index <= 0 || messages[index - 1].Role != ChatRole.Assistant
            || messages[index - 1].Contents.LastOrDefault() is not FunctionCallContent { Name: "read_file" } call
            || call.CallId != page.CallId || page.Message.Role != ChatRole.Tool
            || page.Message.Contents is not [FunctionResultContent { Result: string text } result]
            || result.CallId != page.CallId || text.Length > MaxBytes
            || MetamagicVerifier.Hash(text) != page.Digest || !page.Input.IsCurrent()) return null;

        return text;
    }

    private static int IndexOf(IReadOnlyList<ChatMessage> messages, ChatMessage target)
    {
        for (int i = 0; i < messages.Count; i++)
            if (ReferenceEquals(messages[i], target)) return i;

        return -1;
    }

    internal Projection? Project(List<ChatMessage> messages, string prompt, bool authorized, CancellationToken token)
    {
        if (!authorized || _pages.Count < 2) return null;

        var replacements = new Dictionary<ChatMessage, ChatMessage>(ReferenceEqualityComparer.Instance);

        foreach (var group in _pages.GroupBy(pair => pair.Value.Digest))
        {
            if (group.Count() < 2) continue;

            List<(Page Page, int Index, int Rank)> matches = [];

            string? original = null;

            foreach (var (receipt, page) in group)
            {
                token.ThrowIfCancellationRequested();

                string? text = Recall(receipt, messages, authorized);

                if (text is null || (original is not null && original != text)) return null;

                original = text;

                int index = messages.IndexOf(page.Message);

                int mention = prompt.IndexOf(page.Input.RelativePath, StringComparison.Ordinal);

                matches.Add((page, index, recent ? -index : mention < 0 ? int.MaxValue : mention));
            }

            var keep = matches.OrderBy(item => item.Rank).ThenBy(item => item.Index).First();

            int ordinal = messages.Take(keep.Index + 1).Count(message => message.Role == ChatRole.Tool);

            foreach (var item in matches.Where(item => item.Index != keep.Index))
            {
                string reference = FormattableString.Invariant($"[Exact duplicate of read at tool result #{ordinal}]");

                replacements.Add(item.Page.Message, new(ChatRole.Tool, [new FunctionResultContent(item.Page.CallId, reference)]));
            }
        }

        return replacements.Count == 0 ? null : new Projection(messages, replacements);
    }

    internal sealed class Projection : IDisposable
    {
        private readonly List<ChatMessage> _messages;

        private readonly Dictionary<ChatMessage, ChatMessage> _restore = new(ReferenceEqualityComparer.Instance);

        private readonly ChatMessage[] _tools;

        internal Projection(List<ChatMessage> messages, Dictionary<ChatMessage, ChatMessage> replacements)
        {
            _messages = messages;

            foreach (var (original, reference) in replacements)
            {
                _restore.Add(reference, original);

                messages[messages.IndexOf(original)] = reference;
            }

            _tools = messages.Where(message => message.Role == ChatRole.Tool).ToArray();
        }

        internal bool IsIntact => _messages.Where(message => message.Role == ChatRole.Tool).SequenceEqual(_tools);

        public void Dispose()
        {
            for (int i = 0; i < _messages.Count; i++)
                if (_restore.TryGetValue(_messages[i], out var original)) _messages[i] = original;
        }
    }
}
