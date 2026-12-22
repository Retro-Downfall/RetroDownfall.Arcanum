using System.Text.Json;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Core.Configuration;
using Microsoft.Data.Sqlite;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.Data.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Data.Schema;

namespace RetroDownfall.Arcanum.Infrastructure.Data;

internal sealed partial class MetamagicStore(ICovenantConnectionSource connections, MetamagicVerifier verifier,
    IOptionsSnapshot<ArcanumSettings> settings)
{
    private static readonly Error Unavailable = new(ErrorCodes.Grimoire.MaintenanceUnavailable,
        "The Metamagic store is unavailable.");

    private string? _contract;

    private string? Contract => verifier.Enabled ? _contract ??= verifier.Contract(settings.Value) : null;

    private static async Task<MetamagicPublication> CurrentAsync(SqliteTransaction transaction, CancellationToken ct)
    {
        var bytes = await ReadAsync(transaction, "selection", "active", ct).ConfigureAwait(false);

        return bytes is null ? MetamagicPublication.Initial
            : JsonSerializer.Deserialize(bytes, MetamagicJson.Default.MetamagicPublication) ?? throw new JsonException();
    }

    private MetamagicAttestation? Decode(Guid id, byte[] bytes)
    {
        if (Contract is not { } contract) return null;

        var envelope = JsonSerializer.Deserialize(bytes, MetamagicJson.Default.MetamagicEnvelope);

        var record = envelope is null ? null : verifier.Verify(envelope, contract, stored: true);

        return record?.Binding.Id == id ? record : null;
    }

    private async Task<Dictionary<Guid, MetamagicAttestation?>> RecordsAsync(SqliteTransaction transaction, CancellationToken ct)
    {
        await using var command = transaction.Connection!.CreateCommand();

        command.Transaction = transaction;

        command.CommandText = """
            SELECT q.RecordId,q.Payload,e.Payload FROM metamagic_records q
            LEFT JOIN metamagic_records e ON e.Kind='evidence' AND q.RecordId=e.RecordId
            WHERE q.Kind='qualification' ORDER BY q.RecordId
            """;

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        var rows = new Dictionary<Guid, MetamagicAttestation?>();

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = Guid.ParseExact(reader.GetString(0), "N");

            var record = Decode(id, (byte[])reader[1]);

            if (record?.Measurement is { } score && (reader.IsDBNull(2) || !MetamagicVerifier.Matches((byte[])reader[2], score.Evidence)))
                record = null;

            rows.Add(id, record);
        }

        return rows;
    }

    internal Task<Result<MetamagicStatus>> AttestAsync(MetamagicEnvelope envelope, CancellationToken ct)
    {
        if (Contract is not { } contract || verifier.Verify(envelope, contract) is not { } incoming)
            return Task.FromResult(Result<MetamagicStatus>.Failure(MetamagicPublication.Invalid));

        return RunAsync<MetamagicStatus>(true, async transaction =>
        {
            var records = await RecordsAsync(transaction, ct).ConfigureAwait(false);

            var binding = incoming.Binding;

            string id = binding.Id.ToString("N");

            if (incoming.Stage == "reserve")
            {
                if (records.Count >= 64 || records.ContainsKey(binding.Id)
                    || !await InsertAsync(transaction, "workload", binding.Workload, 0, binding.Id.ToByteArray(), ct).ConfigureAwait(false))
                    return MetamagicPublication.Conflict;
            }
            else
            {
                var prior = records.GetValueOrDefault(binding.Id);

                if (prior?.Binding != binding || prior.Stage != (incoming.Stage == "expose" ? "reserve" : "expose"))
                    return MetamagicPublication.Conflict;
            }

            int generation = incoming.Stage == "reserve" ? 0 : incoming.Stage == "expose" ? 1 : 2;

            if (envelope.Evidence is { } evidence
                && !await InsertAsync(transaction, "evidence", id, 0, evidence, ct).ConfigureAwait(false))
                return MetamagicPublication.Conflict;

            if (!await InsertAsync(transaction, "qualification", id, generation,
                JsonSerializer.SerializeToUtf8Bytes(envelope with { Evidence = null }, MetamagicJson.Default.MetamagicEnvelope), ct).ConfigureAwait(false))
                return MetamagicPublication.Conflict;

            records[binding.Id] = incoming;

            var state = await CurrentAsync(transaction, ct).ConfigureAwait(false);

            return state.Describe(contract, records);
        }, ct);
    }

    internal static async Task InvalidateRestoredAsync(SqliteTransaction transaction, CancellationToken ct)
    {
        await using var command = transaction.Connection!.CreateCommand();

        command.Transaction = transaction;

        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='metamagic_records'";

        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is null) return;

        command.CommandText = "DELETE FROM metamagic_records WHERE Kind <> 'workload'";

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal Task<Result<MetamagicStatus>> ExecuteAsync(MetamagicCommand? command, CancellationToken ct) =>
        RunAsync<MetamagicStatus>(command is not null, async transaction =>
        {
            var json = MetamagicJson.Default;

            if (command is not null && await ReadAsync(transaction, "command", command.CommandId.ToString("N"), ct)
                .ConfigureAwait(false) is { } prior)
            {
                var receipt = JsonSerializer.Deserialize(prior, json.MetamagicReceipt);

                return receipt?.Command == command ? receipt.Response : MetamagicPublication.Conflict;
            }

            var current = await CurrentAsync(transaction, ct).ConfigureAwait(false);

            var records = await RecordsAsync(transaction, ct).ConfigureAwait(false);

            if (command is null) return current.Describe(Contract, records);

            var next = current.Select(command, records);

            if (next.IsFailure) return next.Error;

            if (command.Action == "revoke" && command.Qualification is { } target)
            {
                await using var delete = transaction.Connection!.CreateCommand();

                delete.Transaction = transaction;

                delete.CommandText = "DELETE FROM metamagic_records WHERE (Kind IN ('qualification','evidence') AND RecordId=$id) OR Kind='command'";

                delete.Parameters.AddWithValue("$id", target.ToString("N"));

                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                records.Remove(target);
            }

            if (!await InsertAsync(transaction, "selection", "active", next.Value.Generation,
                JsonSerializer.SerializeToUtf8Bytes(next.Value, json.MetamagicPublication), ct).ConfigureAwait(false))
                return MetamagicPublication.Conflict;

            var saved = new MetamagicReceipt(command, next.Value.Describe(Contract, records));

            if (!await InsertAsync(transaction, "command", command.CommandId.ToString("N"), next.Value.Generation,
                JsonSerializer.SerializeToUtf8Bytes(saved, json.MetamagicReceipt), ct).ConfigureAwait(false))
                return MetamagicPublication.Conflict;

            return saved.Response;
        }, ct);

    // Read just the operator's selection. Local reads never load an evidence attachment
    // or use the qualification verifier. A failed read cannot enable either mode.
    internal async Task<MetamagicPublication?> SelectionAsync(CancellationToken ct)
    {
        var result = await RunAsync<MetamagicPublication>(false, async transaction =>
            await CurrentAsync(transaction, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

        return result.IsSuccess ? result.Value : null;
    }

    internal async Task<MetamagicBinding?> PinAsync(Guid? pinned, CancellationToken ct)
    {
        if (!verifier.Enabled) return null;

        var result = await RunAsync<MetamagicBinding>(false, async transaction =>
        {
            var id = pinned ?? (await CurrentAsync(transaction, ct).ConfigureAwait(false)).Active;

            if (id is null) return MetamagicPublication.Invalid;

            var bytes = await ReadAsync(transaction, "qualification", id.Value.ToString("N"), ct).ConfigureAwait(false);

            if (bytes is null || Decode(id.Value, bytes) is not { Measurement.Eligible: true } record)
                return MetamagicPublication.Invalid;

            var evidence = await ReadAsync(transaction, "evidence", id.Value.ToString("N"), ct).ConfigureAwait(false);

            return MetamagicVerifier.Matches(evidence, record.Measurement.Evidence)
                ? record.Binding : MetamagicPublication.Invalid;
        }, ct).ConfigureAwait(false);

        return result.IsSuccess ? result.Value : null;
    }

    private async Task<Result<T>> RunAsync<T>(bool write,
        Func<SqliteTransaction, Task<Result<T>>> action, CancellationToken ct)
    {
        try
        {
            return await SqliteBusyRetry.ExecuteAsync(async () =>
            {
                var connection = await connections.GetOpenCoreConnectionAsync(ct).ConfigureAwait(false);

                await using var transaction = connection.BeginTransaction(deferred: !write);

                if (await GrimoireCoreSchemaVersion.ReadAsync(connection, ct, transaction).ConfigureAwait(false) < 45)
                    return Result<T>.Failure(Unavailable);

                var result = await action(transaction).ConfigureAwait(false);

                if (result.IsSuccess) await transaction.CommitAsync(ct).ConfigureAwait(false);

                return result;
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or ArgumentException or InvalidOperationException or OverflowException)
        {
            return Unavailable;
        }
    }

    private static async Task<byte[]?> ReadAsync(SqliteTransaction transaction, string kind, string id, CancellationToken ct)
    {
        await using var command = transaction.Connection!.CreateCommand();

        command.Transaction = transaction;

        command.CommandText = "SELECT Payload FROM metamagic_records WHERE Kind=$kind AND RecordId=$id";

        command.Parameters.AddWithValue("$kind", kind);

        command.Parameters.AddWithValue("$id", id);

        return (byte[]?)await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> InsertAsync(SqliteTransaction transaction, string kind, string id,
        long generation, byte[] payload, CancellationToken ct)
    {
        await using var command = transaction.Connection!.CreateCommand();

        command.Transaction = transaction;

        command.CommandText = """
            INSERT INTO metamagic_records(Kind,RecordId,Generation,Payload) VALUES ($kind,$id,$generation,$payload)
            ON CONFLICT(Kind,RecordId) DO UPDATE SET Generation=excluded.Generation,Payload=excluded.Payload
            WHERE excluded.Kind IN ('selection','qualification') AND metamagic_records.Generation=excluded.Generation-1
            """;

        command.Parameters.AddWithValue("$kind", kind);

        command.Parameters.AddWithValue("$id", id);

        command.Parameters.AddWithValue("$generation", generation);

        command.Parameters.AddWithValue("$payload", payload);

        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }
}
