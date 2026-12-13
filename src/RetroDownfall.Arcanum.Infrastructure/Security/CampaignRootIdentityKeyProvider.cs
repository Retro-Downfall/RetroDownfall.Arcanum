using System.Security.Cryptography;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Secrets.Security;
using Serilog;

namespace RetroDownfall.Arcanum.Infrastructure.Security;

/// <summary>
/// Copies only an already-persisted Campaign root-identity key for recovery work.
/// </summary>
/// <remarks>
/// Like the ordinary read port, this one never creates a credential. Recovery that cannot prove the
/// existing key must stop before it opens any registered root.
/// </remarks>
internal interface ICampaignRootIdentityRecoveryKeyProvider
{
    /// <summary>Copies the exact 32-byte existing key without generating one.</summary>
    bool TryCopyExistingRootIdentityKey(Span<byte> destination);
}

/// <summary>The outcome of asking for the Campaign root-identity key to exist.</summary>
internal enum CampaignRootIdentityKeyState
{
    /// <summary>The key was already in the credential store.</summary>
    Present,

    /// <summary>The account was absent, no root was registered, and this call wrote and read back a new key.</summary>
    Created,

    /// <summary>The account is absent while registered roots exist, so no replacement was created.</summary>
    Lost,

    /// <summary>The store failed, or holds a value that is not a key, or did not return what was written.</summary>
    Unavailable,
}

/// <summary>
/// The one entry point that may create the Campaign root-identity key.
/// </summary>
/// <remarks>
/// Taking the caller's evidence is what keeps creation safe: the provider cannot look at the Grimoire
/// itself, and a key that is missing while a registered root exists is a lost key, not a new
/// installation. A reader never creates; only the registration flow, which has the Grimoire connection
/// and has just counted the registered roots, does.
/// </remarks>
internal interface ICampaignRootIdentityKeyCreator
{
    /// <summary>
    /// Makes sure the key exists, creating it only when the account is absent and no root is registered.
    /// </summary>
    /// <param name="registeredRootsExist">
    /// True when any Campaign root registration (or marker cleanup intent) is recorded, so a missing key
    /// can only be a lost one.
    /// </param>
    CampaignRootIdentityKeyState OpenOrCreateRootIdentityKey(bool registeredRootsExist);

    Task<CampaignRootIdentityKeyState> OpenOrCreateRootIdentityKeyAsync(
        bool registeredRootsExist,
        CancellationToken cancellationToken);
}

internal enum CampaignRootIdentityKeyAvailability
{
    Present,
    Absent,
    Unavailable,
}

/// <summary>
/// Owns the installation-private secret behind every Campaign physical-root identity.
/// </summary>
/// <remarks>
/// Stored under its own OS credential account rather than derived from the master API key, because its
/// lifetime is different: rotating the API key must not invalidate every registered Campaign root, and
/// a Covenant reset must not either. Only a full installation reset removes it, and at that point every
/// registration is gone with it (§10.12).
///
/// <para>Loaded lazily on first use and cached for the process. The cache matters on the turn path:
/// resolution runs before every session-backed turn, and an OS keychain read per turn would be both
/// slow and, on some platforms, a user-visible prompt.</para>
///
/// <para>Only registration creates the key, and only after a conclusive absence with no registered root
/// evidence. Read cancellation leaves the native call outstanding. Its eventual result can settle the
/// process cache, but it grants no authority to the caller that stopped waiting.</para>
///
/// <para>A failed resolution is cached exactly like a successful one, because it is the failure path
/// that the cache exists for: a store that is unavailable (headless Linux with no Secret Service) or
/// that refuses the read (a macOS keychain ACL invalidated by a resign) fails on every attempt, so
/// retrying per turn buys nothing and costs a warning per turn — or, on macOS, a confidential-information
/// prompt per turn that the operator cannot dismiss for good. An absent account is cached for ordinary
/// reads too (one probe per process), but it is not a failure: the registration entry point and the
/// recovery read both look again, so a key created since is found without a restart. Recovery from a
/// failed or malformed credential is to repair it, then restart the process. There is no in-process
/// repair entry point yet (§10.12).</para>
/// </remarks>
internal sealed class CampaignRootIdentityKeyProvider(
    IOsCredentialStore credentials,
    CancellationToken applicationStopping = default)
    : ICampaignRootIdentityKeyProvider,
        ICampaignRootIdentityRecoveryKeyProvider,
        ICampaignRootIdentityKeyCreator,
        IDisposable
{
    /// <summary>The dedicated credential account. Never shared with another Arcanum secret.</summary>
    internal const string Account = ArcanumCredentialIdentity.CampaignRootIdentityKeyAccount;

    private const int KeyBytes = 32;

    private readonly Lock _gate = new();

    private readonly IOsCredentialStore _credentials =
        credentials ?? throw new ArgumentNullException(nameof(credentials));

    private readonly CancellationTokenSource _disposedSignal = new();

    private byte[]? _key;

    private Resolution _resolution;

    private NativeOperation? _nativeOperation;

    private bool _disposed;

    private enum Resolution
    {
        Unresolved,
        Present,
        Absent,
        Failed,
    }

    private enum ProbeOutcome
    {
        Present,
        Created,
        Absent,
        Malformed,
        Unreadable,
    }

    private sealed class NativeOperation(bool create, bool rememberFailure)
    {
        internal bool Create { get; } = create;

        internal bool RememberFailure { get; set; } = rememberFailure;

        internal TaskCompletionSource<ProbeOutcome> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal async ValueTask<CampaignRootIdentityKeyAvailability> PrepareRootIdentityKeyAsync(
        CancellationToken cancellationToken,
        Func<CancellationToken, ValueTask>? onCredentialWait = null)
    {
        ProbeOutcome result = await ResolveKeyAsync(
            refresh: false, rememberFailure: true, cancellationToken, onCredentialWait)
            .ConfigureAwait(false);

        return result switch
        {
            ProbeOutcome.Present or ProbeOutcome.Created => CampaignRootIdentityKeyAvailability.Present,
            ProbeOutcome.Absent => CampaignRootIdentityKeyAvailability.Absent,
            _ => CampaignRootIdentityKeyAvailability.Unavailable,
        };
    }

    /// <inheritdoc/>
    public bool TryCopyRootIdentityKey(Span<byte> destination)
    {
        if (destination.Length < KeyBytes)
        {
            return false;
        }

        _ = PrepareRootIdentityKeyAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();

        return TryCopyCachedKey(destination);
    }

    /// <inheritdoc/>
    public bool TryCopyExistingRootIdentityKey(Span<byte> destination)
    {
        if (destination.Length != KeyBytes)
        {
            return false;
        }

        _ = ResolveKeyAsync(refresh: true, rememberFailure: false, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        return TryCopyCachedKey(destination);
    }

    private bool TryCopyCachedKey(Span<byte> destination)
    {
        lock (_gate)
        {
            if (_key is null)
            {
                return false;
            }

            _key.CopyTo(destination);

            return true;
        }
    }

    public CampaignRootIdentityKeyState OpenOrCreateRootIdentityKey(bool registeredRootsExist) =>
        OpenOrCreateRootIdentityKeyAsync(registeredRootsExist, CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc/>
    public async Task<CampaignRootIdentityKeyState> OpenOrCreateRootIdentityKeyAsync(
        bool registeredRootsExist,
        CancellationToken cancellationToken)
    {
        ProbeOutcome outcome = await ResolveKeyAsync(
            refresh: true, rememberFailure: true, cancellationToken).ConfigureAwait(false);

        bool ownsCreation = false;

        while (outcome is ProbeOutcome.Absent)
        {
            if (registeredRootsExist)
            {
                Log.Warning(
                    "The Campaign root-identity key is missing while Campaign roots are registered; no replacement is created.");

                return CampaignRootIdentityKeyState.Lost;
            }

            Task<ProbeOutcome> operation;

            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (_disposed || applicationStopping.IsCancellationRequested)
                {
                    return CampaignRootIdentityKeyState.Unavailable;
                }

                if (_key is not null)
                {
                    return CampaignRootIdentityKeyState.Present;
                }

                if (_nativeOperation is null && _resolution is not Resolution.Absent)
                {
                    return CampaignRootIdentityKeyState.Unavailable;
                }

                ownsCreation = _nativeOperation is null;

                NativeOperation pending = _nativeOperation ?? StartOperation(create: true, rememberFailure: false);

                operation = pending.Completion.Task;
            }

            outcome = await WaitForOperationAsync(operation, cancellationToken).ConfigureAwait(false);
        }

        return outcome switch
        {
            ProbeOutcome.Created when ownsCreation => CampaignRootIdentityKeyState.Created,
            ProbeOutcome.Present or ProbeOutcome.Created => CampaignRootIdentityKeyState.Present,
            _ => CampaignRootIdentityKeyState.Unavailable,
        };
    }

    private ValueTask<ProbeOutcome> ResolveKeyAsync(
        bool refresh,
        bool rememberFailure,
        CancellationToken cancellationToken,
        Func<CancellationToken, ValueTask>? onCredentialWait = null)
    {
        Task<ProbeOutcome> operation;

        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_disposed)
            {
                return ValueTask.FromResult(ProbeOutcome.Unreadable);
            }

            if (_key is not null)
            {
                return ValueTask.FromResult(ProbeOutcome.Present);
            }

            if (applicationStopping.IsCancellationRequested
                || (_nativeOperation is null && _resolution is Resolution.Failed && !(refresh && rememberFailure)))
            {
                return ValueTask.FromResult(ProbeOutcome.Unreadable);
            }

            if (_nativeOperation is null && _resolution is Resolution.Absent && !refresh)
            {
                return ValueTask.FromResult(ProbeOutcome.Absent);
            }

            NativeOperation pending = _nativeOperation ?? StartOperation(create: false, rememberFailure);

            if (!pending.Create)
            {
                pending.RememberFailure |= rememberFailure;
            }

            operation = pending.Completion.Task;
        }

        return WaitForOperationAsync(operation, cancellationToken, onCredentialWait);
    }

    private async ValueTask<ProbeOutcome> WaitForOperationAsync(
        Task<ProbeOutcome> operation,
        CancellationToken cancellationToken,
        Func<CancellationToken, ValueTask>? onCredentialWait = null)
    {
        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, applicationStopping, _disposedSignal.Token);

        try
        {
            if (!operation.IsCompleted && onCredentialWait is not null)
            {
                await onCredentialWait(wait.Token).ConfigureAwait(false);
            }

            ProbeOutcome result = await operation.WaitAsync(wait.Token).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            return wait.IsCancellationRequested ? ProbeOutcome.Unreadable : result;
        }
        catch (OperationCanceledException) when (
            wait.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return ProbeOutcome.Unreadable;
        }
    }

    // Called under the state lock. The worker captures the provider and operation only, so request
    // abort, authority, storage admission and other ambient state remain with the waiting caller.
    private NativeOperation StartOperation(bool create, bool rememberFailure)
    {
        NativeOperation operation = new(create, rememberFailure);

        _nativeOperation = operation;

        ThreadPool.UnsafeQueueUserWorkItem(
            static state => state.Provider.ExecuteOperation(state.Operation),
            (Provider: this, Operation: operation),
            preferLocal: false);

        return operation;
    }

    private void ExecuteOperation(NativeOperation operation)
    {
        try
        {
            (ProbeOutcome outcome, byte[]? key) = operation.Create
                ? Create()
                : Probe(ordinary: operation.RememberFailure);

            lock (_gate)
            {
                if (_disposed)
                {
                    if (key is not null)
                    {
                        CryptographicOperations.ZeroMemory(key);
                    }

                    outcome = ProbeOutcome.Unreadable;
                }
                else if (key is not null)
                {
                    _key = key;

                    _resolution = Resolution.Present;
                }
                else if (operation.Create)
                {
                    _resolution = Resolution.Unresolved;
                }
                else if (operation.RememberFailure)
                {
                    _resolution = outcome is ProbeOutcome.Absent ? Resolution.Absent : Resolution.Failed;
                }

                _nativeOperation = null;

                operation.Completion.SetResult(outcome);
            }
        }
        catch (Exception exception)
        {
            lock (_gate)
            {
                _nativeOperation = null;

                operation.Completion.SetException(exception);

                // A canceled caller may have left no waiter for this failure.
                _ = operation.Completion.Task.Exception;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            if (_key is { } key)
            {
                CryptographicOperations.ZeroMemory(key);

                _key = null;
            }
        }

        _disposedSignal.Cancel();
    }

    /// <summary>
    /// Writes a new key and publishes it only after reading back exactly what was written.
    /// </summary>
    /// <remarks>
    /// An echo of what was handed to the store is not proof of persistence, so nothing is recorded under
    /// a key the store cannot return. Every refusal here leaves the process unresolved, so the next read
    /// looks at the account again instead of caching a state this call did not establish.
    /// </remarks>
    private (ProbeOutcome Outcome, byte[]? Key) Create()
    {
        byte[] created = RandomNumberGenerator.GetBytes(KeyBytes);

        try
        {
            OsCredentialStoreResult written = _credentials.Set(
                ArcanumCredentialIdentity.Service,
                Account,
                Convert.ToBase64String(created));

            if (written.Status is not OsCredentialStoreStatus.Ok)
            {
                Log.Warning(
                    "The Campaign root-identity key could not be created ({Status}); Campaign path identities stay unresolved.",
                    written.Status);

                return (ProbeOutcome.Unreadable, null);
            }

            (ProbeOutcome outcome, byte[]? confirmed) = Probe(ordinary: false);

            if (outcome is not ProbeOutcome.Present
                || confirmed is null
                || !CryptographicOperations.FixedTimeEquals(confirmed, created))
            {
                if (confirmed is not null)
                {
                    CryptographicOperations.ZeroMemory(confirmed);
                }

                Log.Warning(
                    "The Campaign root-identity key could not be read back after it was written; Campaign path identities stay unresolved.");

                return (ProbeOutcome.Unreadable, null);
            }

            return (ProbeOutcome.Created, confirmed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(created);
        }
    }

    /// <summary>
    /// Classifies one read of the account. <see cref="ProbeOutcome.Present"/> always carries the key.
    /// </summary>
    /// <param name="ordinary">
    /// True for the readers and the registration path, which say why a key is unusable; false for the
    /// recovery read and the read-back, whose callers report their own outcome.
    /// </param>
    private (ProbeOutcome Outcome, byte[]? Key) Probe(bool ordinary)
    {
        try
        {
            OsCredentialStoreResult existing = _credentials.TryGet(
                ArcanumCredentialIdentity.Service,
                Account);

            if (existing.Status is OsCredentialStoreStatus.NotFound)
            {
                return (ProbeOutcome.Absent, null);
            }

            if (existing.Status is not OsCredentialStoreStatus.Ok)
            {
                if (ordinary)
                {
                    Log.Warning(
                        "The Campaign root-identity key could not be read ({Status}); Campaign path identities stay unresolved.",
                        existing.Status);
                }

                return (ProbeOutcome.Unreadable, null);
            }

            // An Ok with an empty value is malformed, not absent: an absent account reports NotFound.
            if (existing.Value is not { Length: > 0 } stored)
            {
                return (ProbeOutcome.Malformed, null);
            }

            byte[] decoded = Convert.FromBase64String(stored);

            if (decoded.Length == KeyBytes)
            {
                return (ProbeOutcome.Present, decoded);
            }

            CryptographicOperations.ZeroMemory(decoded);

            if (ordinary)
            {
                Log.Warning(
                    "The Campaign root-identity key is malformed; Campaign path identities stay unresolved until it is repaired.");
            }

            return (ProbeOutcome.Malformed, null);
        }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException)
        {
            Log.Warning(
                exception,
                ordinary
                    ? "The Campaign root-identity key could not be resolved."
                    : "The existing Campaign root-identity key could not be resolved.");

            return (ProbeOutcome.Malformed, null);
        }
    }
}
