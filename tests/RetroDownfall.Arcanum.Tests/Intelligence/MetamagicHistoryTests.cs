using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Infrastructure.Mcp;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class MetamagicHistoryTests
{
    [Fact]
    public void Exact_recall_requires_the_original_admitted_pair_and_current_input()
    {
        string root = Directory.CreateTempSubdirectory().FullName;

        try
        {
            var history = new MetamagicHistory(false);

            List<ChatMessage> messages = [];

            string literal = new('x', 2048);

            Guid Add(string path)
            {
                File.WriteAllText(Path.Combine(root, path), literal);

                var input = NativeReadFileInput.TryCapture(root, path);

                Assert.NotNull(input);

                Guid receipt = Guid.NewGuid();

                messages.Add(new(ChatRole.Assistant, [new FunctionCallContent(path, "read_file")]));

                messages.Add(new(ChatRole.Tool, [new FunctionResultContent(path, literal)]));

                history.Observe(new(receipt, new(input, 1, 1)), messages[^1]);

                return receipt;
            }

            Guid first = Add("first.txt");

            Guid second = Add("second.txt");

            Add("third.txt");

            Assert.Equal(literal, history.Recall(first, messages, true));

            Assert.Null(history.Recall(first, messages, false));

            Assert.Null(history.Recall(Guid.NewGuid(), messages, true));

            Assert.Null(history.Recall(first, [new(ChatRole.System, literal), .. messages.Skip(2)], true));

            Assert.Null(history.Recall(first, [messages[2], messages[1]], true));

            Assert.Null(history.Project(messages, "", false, default));

            Assert.Throws<OperationCanceledException>(() => history.Project(messages, "", true, new(true)));

            var original = messages.ToArray();

            using (var projection = history.Project(messages, "Use second.txt", true, default))
            {
                Assert.NotNull(projection);

                Assert.True(projection.IsIntact);

                Assert.Same(original[3], messages[3]);

                Assert.NotSame(original[1], messages[1]);

                Assert.NotSame(original[5], messages[5]);

                messages.RemoveRange(2, 2);

                Assert.False(projection.IsIntact);
            }

            Assert.Same(original[1], messages[1]);

            Assert.Same(original[5], messages[3]);

            Assert.Null(history.Recall(second, messages, true));

            Assert.Null(history.Project(messages, "", true, default));

            messages.InsertRange(2, original[2..4]);

            messages[1].Contents[0] = new FunctionResultContent("first.txt", literal + "edited");

            Assert.Null(history.Recall(first, messages, true));

            Assert.Null(history.Project(messages, "", true, default));

            messages[1].Contents[0] = new FunctionResultContent("first.txt", literal);

            File.WriteAllText(Path.Combine(root, "second.txt"), "changed");

            Assert.Null(history.Recall(second, messages, true));

            Assert.Null(history.Project(messages, "", true, default));

            File.Delete(Path.Combine(root, "first.txt"));

            Assert.Null(history.Recall(first, messages, true));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Missing_host_configuration_keeps_ordinary_work_unselected()
    {
        InferenceWorkRegistry registry = new(TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<InferenceWorkRegistry>.Instance);

        var work = registry.Begin(new("read", SessionId: Guid.NewGuid()));

        Assert.Null(work.Metamagic);

        await work.SettleAsync();
    }

    [Fact]
    public void Versioned_history_only_changes_context_in_the_guarded_program()
    {
        var full = MetamagicHarness.Guarded;

        var compact = MetamagicHarness.HistoryCombined;

        Assert.Equal("fbe7545429bfe0265196d43a6f759505a5e8308b441329b7317b5face6b07b69", compact.Digest);

        Assert.NotEqual(full.Digest, compact.Digest);

        Assert.Equal(full.Definition.Edges.ToArray(), compact.Definition.Edges.ToArray());

        Assert.Equal(full.Definition.Nodes.Where(n => n != full.Entry), compact.Definition.Nodes.Where(n => n != compact.Entry));

        Assert.Equal(compact.Digest, MetamagicHarness.Decode(compact.Encode()).Value.Digest);
    }
}
