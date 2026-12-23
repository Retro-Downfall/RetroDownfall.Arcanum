using System.Runtime.Versioning;
using RetroDownfall.Arcanum.Secrets.Security;

namespace RetroDownfall.Arcanum.Tests.Security;

[Collection("ProcessEnvironment")]
public sealed class MacOsKeychainAccessTests
{
    [SkippableFact]
    [SupportedOSPlatform("macos")]
    public void Native_interaction_flag_is_suppressed_only_during_the_synchronous_lookup()
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "Requires Security.framework.");

        // Only the process interaction flag is real. Never touch the login Keychain or an item.
        Assert.Equal(0, MacOsCredentialStore.SecKeychainGetUserInteractionAllowed(out byte original));

        using CancellationTokenSource ready = new();

        MacOsKeychainAccess access = MacOsCredentialStore.ForHost(ready.Token,
            (string _, out int status) =>
            {
                Assert.Equal(0, MacOsCredentialStore.SecKeychainGetUserInteractionAllowed(out byte observed));

                Assert.Equal(0, observed);

                status = -25308;

                return OsCredentialStoreResult.Failed("interaction required");
            });

        Assert.Equal(OsCredentialStoreStatus.Failed, access.Read("fixture", silent: true).Status);

        Assert.Equal(0, MacOsCredentialStore.SecKeychainGetUserInteractionAllowed(out byte restored));

        Assert.Equal(original, restored);
    }

    [Fact]
    public void Startup_spends_at_most_two_authorizations_and_only_on_protected_items()
    {
        using CancellationTokenSource ready = new();

        Keychain keychain = new();

        MacOsKeychainAccess access = keychain.Create(ready.Token);

        Assert.Equal(OsCredentialStoreStatus.NotFound, access.Read("absent").Status);

        Assert.Equal("available", access.Read("trusted").Value);

        Assert.Equal(OsCredentialStoreStatus.Failed, access.Read("mirror", silent: true).Status);

        Assert.Empty(keychain.Prompts);

        Assert.Equal("authorized", access.Read("first").Value);

        Assert.Equal(OsCredentialStoreStatus.Failed, access.Read("denied").Status);

        Assert.Equal(OsCredentialStoreStatus.Failed, access.Read("third").Status);

        Assert.Equal("available", access.Read("trusted").Value);

        Assert.Equal(["first", "denied"], keychain.Prompts);

        ready.Cancel();

        Assert.Equal("authorized", access.Read("third").Value);

        Assert.Equal(["first", "denied", "third"], keychain.Prompts);
    }

    [Fact]
    public void A_denied_item_does_not_reopen_during_the_same_start()
    {
        using CancellationTokenSource ready = new();

        Keychain keychain = new();

        MacOsKeychainAccess access = keychain.Create(ready.Token);

        Assert.Equal(OsCredentialStoreStatus.Failed, access.Read("denied").Status);

        Assert.Equal(OsCredentialStoreStatus.Failed, access.Read("denied").Status);

        Assert.Equal("authorized", access.Read("second").Value);

        Assert.Equal(["denied", "second"], keychain.Prompts);
    }

    [Fact]
    public void A_locked_keychain_can_request_an_unlock_and_recovery_can_revalidate_its_records()
    {
        using CancellationTokenSource ready = new();

        Keychain keychain = new();

        MacOsKeychainAccess access = keychain.Create(ready.Token);

        Assert.Equal("authorized", access.Read("locked").Value);

        Assert.Equal("authorized", access.Read("second").Value);

        string suffix = new('a', ArcanumCredentialIdentity.ProfileNamespaceSuffixLength);

        string identity = ArcanumCredentialIdentity.BackupRestoreJournalInstallationAccount(suffix);

        string[] required =
        [
            identity,
            ArcanumCredentialIdentity.BackupRestoreJournalAnchorAccount(suffix),
            ArcanumCredentialIdentity.BackupRestoreJournalKeyAccount(suffix),
            ArcanumCredentialIdentity.InstallationResetActiveAnchorAccount(suffix),
            ArcanumCredentialIdentity.GrimoireTransitionJournalKeyAccount(suffix),
            ArcanumCredentialIdentity.HostProcessToolsTaintAccount,
            identity,
        ];

        foreach (string account in required)
        {
            Assert.Equal("authorized", access.Read(account).Value);
        }

        Assert.Equal(["locked", "second", .. required], keychain.Prompts);
    }

    [Fact]
    public void Silent_native_failure_restores_interaction_and_never_retries_other_errors()
    {
        using CancellationTokenSource ready = new();

        Keychain keychain = new();

        MacOsKeychainAccess access = keychain.Create(ready.Token);

        Assert.Throws<InvalidOperationException>(() => access.Read("throws"));

        Assert.True(keychain.Interactive);

        Assert.Equal(OsCredentialStoreStatus.Failed, access.Read("error").Status);

        Assert.Empty(keychain.Prompts);

        Assert.True(keychain.Interactive);
    }

    [Fact]
    public void Never_enables_interaction_when_the_caller_has_disabled_it()
    {
        using CancellationTokenSource ready = new();

        Keychain keychain = new() { Interactive = false };

        MacOsKeychainAccess access = keychain.Create(ready.Token);

        Assert.Equal(OsCredentialStoreStatus.Failed, access.Read("locked").Status);

        Assert.False(keychain.Interactive);

        Assert.Empty(keychain.Prompts);
    }

    internal sealed class Keychain
    {
        internal bool Interactive { get; set; } = true;

        internal string AuthorizedValue { get; set; } = "authorized";

        internal string? TrustedFileKey { get; init; }

        internal List<string> Prompts { get; } = [];

        internal MacOsKeychainAccess Create(CancellationToken ready) =>
            new(ready,
                (out byte allowed) =>
                {
                    allowed = Interactive ? (byte)1 : (byte)0;

                    return 0;
                },
                allowed =>
                {
                    Interactive = allowed != 0;

                    return 0;
                },
                Read);

        private OsCredentialStoreResult Read(string account, out int status)
        {
            status = 0;

            switch (account)
            {
                case "absent":
                    status = -25300;

                    return OsCredentialStoreResult.NotFound();

                case "trusted":
                    return OsCredentialStoreResult.Ok("available");

                case ArcanumCredentialIdentity.FileEncryptionKeyAccount when TrustedFileKey is not null:
                    return OsCredentialStoreResult.Ok(TrustedFileKey);

                case "throws":
                    throw new InvalidOperationException();

                case "error":
                    status = -25293;

                    return OsCredentialStoreResult.Failed("denied");
            }

            if (!Interactive)
            {
                status = account == "locked" ? -25315 : -25308;

                return OsCredentialStoreResult.Failed("interaction required");
            }

            Prompts.Add(account);

            return account == "denied"
                ? OsCredentialStoreResult.Failed("denied")
                : OsCredentialStoreResult.Ok(AuthorizedValue);
        }
    }
}
