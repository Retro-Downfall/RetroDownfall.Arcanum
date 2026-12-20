using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class OwnerTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();

    public void Dispose() => _root.Delete(true);

    private string State => Path.Join(_root.FullName, "state");

    private static readonly string Pin = Wire.Digest("frozen");

    [Fact]
    public void Two_generations_match_the_existing_signed_manifest()
    {
        var first = Manifest.Extend(null, "plan:retained", "context:history");

        var next = Manifest.Extend(first, "plan:chain", "scope:knownPair", "prompt:hint");

        Assert.Equal("3707d80dac6a66119e8315fa4b1413c4cd348d43a0c7cb43296bd8fd07e1b309", Manifest.Revision(next));

        Assert.Equal("d5347ac71ad7370295cfc0a9e9472309727817a8dded840bf61979fe4f0f275c", Manifest.Patch(next));

        Assert.Throws<InvalidDataException>(() => Manifest.Extend(first, "scope:validation"));

        next["lineage"]![1]!["parent"] = Manifest.Revision(null);

        Assert.Throws<InvalidDataException>(() => Manifest.Revision(next));
    }

    [Fact]
    public void Claim_precedes_dispatch_interruption_and_erasure_cannot_run_again()
    {
        int sends = 0;

        Assert.Throws<OperationCanceledException>(() => Receipt.Execute(State, Pin, fence =>
        {
            Assert.True(fence());

            sends++;

            throw new OperationCanceledException();
        }));

        JsonObject Send(Func<bool> fence)
        {
            sends++;

            return new();
        }

        Assert.Equal("reconciliationRequired", Receipt.Execute(State, Pin, Send)["outcome"].Text());

        Receipt.Erase(State);

        Assert.Equal("reconciliationRequired", Receipt.Execute(State, Pin, Send)["outcome"].Text());

        Assert.Equal(1, sends);
    }

    [Fact]
    public void Exact_replay_checks_pin_checksum_and_owner()
    {
        var result = Receipt.Execute(State, Pin, _ => new() { ["cost"] = 1.0 });

        Assert.Equal(Wire.Digest(result), Wire.Digest(Receipt.Execute(State, Pin, _ => throw new Exception())));

        Assert.Throws<InvalidDataException>(() => Receipt.Execute(State, Wire.Hash("other"), _ => new()));

        var path = Path.Join(State, "result");

        File.WriteAllText(path, File.ReadAllText(path).Replace("1.0", "2.0", StringComparison.Ordinal));

        Assert.Throws<InvalidDataException>(() => Receipt.Inspect(State));
    }

    [Fact]
    public void Erasure_does_not_delete_unrelated_files_and_publication_is_private()
    {
        Directory.CreateDirectory(State);

        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(State, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var foreign = Path.Join(State, "result");

        File.WriteAllText(foreign, "unrelated");

        Assert.ThrowsAny<System.Text.Json.JsonException>(() => Receipt.Erase(State));

        Assert.Equal("unrelated", File.ReadAllText(foreign));

        var owner = State + "-other";

        Receipt.Execute(owner, Pin, _ => new() { ["outcome"] = "done" });

        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Join(owner, "result")));

        Receipt.Erase(owner);

        Assert.Equal("reconciliationRequired", Receipt.Inspect(owner)["outcome"].Text());
    }

    [Fact]
    public void No_second_owner_can_modify_a_live_claim()
    {
        Receipt.Execute(State, Pin, _ =>
        {
            Assert.ThrowsAny<IOException>(() => Receipt.Erase(State));

            return new() { ["outcome"] = "done" };
        });
    }

    [Fact]
    public void Owner_loss_fences_publication()
    {
        Assert.ThrowsAny<IOException>(() => Receipt.Execute(State, Pin, fence =>
        {
            Directory.Move(State, State + ".moved");

            Directory.CreateDirectory(State);

            Assert.False(fence());

            return new();
        }));

        Assert.False(File.Exists(Path.Join(State, "result")));
    }
}
