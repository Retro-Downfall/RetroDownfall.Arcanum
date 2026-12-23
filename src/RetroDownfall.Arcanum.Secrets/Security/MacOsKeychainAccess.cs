namespace RetroDownfall.Arcanum.Secrets.Security;

/// <summary>
/// One host's Keychain authorizations, shared by all startup services until ApplicationStarted.
/// Holds account names only. The native interaction flag, unlike the two authorizations, belongs
/// to the process. Only a synchronous lookup runs with it disabled.
/// </summary>
internal sealed class MacOsKeychainAccess(
    CancellationToken applicationStarted,
    MacOsKeychainAccess.GetInteraction getInteraction,
    Func<byte, int> setInteraction,
    MacOsKeychainAccess.ReadPassword readPassword,
    Func<string, OsCredentialStoreStatus>? probePresence = null)
{
    internal delegate int GetInteraction(out byte allowed);

    internal delegate OsCredentialStoreResult ReadPassword(string account, out int status);

    private const int InteractionNotAllowed = -25308;

    private const int InteractionRequired = -25315;

    private const int MaxAuthorizations = 2;

    private static readonly ReaderWriterLockSlim InteractionGate = new();

    private readonly HashSet<string> _requested = new(StringComparer.Ordinal);

    internal bool IsStarting => !applicationStarted.IsCancellationRequested;

    internal OsCredentialStoreResult Read(string account, bool silent = false)
    {
        // An interrupted reset, restore or offline transition can require several independent
        // protected records and fresh revalidation of a previous read. Refusing a third read
        // there can permanently strand an installation. The taint check is also mandatory.
        if (!silent && (!IsStarting || IsRecoveryEvidence(account)))
        {
            using OrdinaryAccess access = new();

            return readPassword(account, out _);
        }

        // An unanswered dialog can outlive a bounded credential read. Never queue startup behind
        // it indefinitely. A metadata-only query can still prove a different item absent.
        if (!InteractionGate.TryEnterWriteLock(TimeSpan.FromSeconds(1)))
        {
            return probePresence?.Invoke(account) == OsCredentialStoreStatus.NotFound
                ? OsCredentialStoreResult.NotFound()
                : OsCredentialStoreResult.Failed("Another Keychain operation is awaiting authorization.");
        }

        try
        {
            if (getInteraction(out byte allowed) != 0)
            {
                return OsCredentialStoreResult.Failed("Could not check Keychain interaction settings.");
            }

            if (allowed == 0)
            {
                return readPassword(account, out _);
            }

            if (setInteraction(0) != 0)
            {
                return OsCredentialStoreResult.Failed("Could not disable Keychain interaction.");
            }

            OsCredentialStoreResult result;

            int status;

            int restored;

            try
            {
                result = readPassword(account, out status);
            }
            finally
            {
                restored = setInteraction(allowed);
            }

            if (restored != 0)
            {
                return OsCredentialStoreResult.Failed("Could not restore Keychain interaction settings.");
            }

            if (silent || status is not (InteractionNotAllowed or InteractionRequired))
            {
                return result;
            }

            if (_requested.Count >= MaxAuthorizations || !_requested.Add(account))
            {
                return OsCredentialStoreResult.Failed(
                    "Keychain access still requires authorization. Check Arcanum access in Keychain Access and retry.");
            }
        }
        finally
        {
            InteractionGate.ExitWriteLock();
        }

        using OrdinaryAccess authorization = new();

        return readPassword(account, out _);
    }

    private static bool IsRecoveryEvidence(string account) =>
        account == ArcanumCredentialIdentity.HostProcessToolsTaintAccount
        || ArcanumCredentialIdentity.IsBackupRestoreJournalAccount(account)
        || ArcanumCredentialIdentity.IsInstallationResetActiveAccount(account)
        || ArcanumCredentialIdentity.IsGrimoireTransitionJournalAccount(account);

    /// <summary>Ordinary calls can run concurrently, but never with the process flag suppressed.</summary>
    internal readonly ref struct OrdinaryAccess
    {
        public OrdinaryAccess() => InteractionGate.EnterReadLock();

        public void Dispose() => InteractionGate.ExitReadLock();
    }
}
