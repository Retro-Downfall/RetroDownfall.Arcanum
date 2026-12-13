using System.Runtime.Versioning;
using RetroDownfall.Arcanum.Secrets.Security;

namespace RetroDownfall.Arcanum.Tests.Security;

[SupportedOSPlatform("macos")]
public sealed class MacOsCredentialStoreDefaultWriteTests
{
    [Theory]
    [InlineData(-25307, 0, 0)]
    [InlineData(0, 0, 0)]
    [InlineData(0, 42, -25294)]
    public void An_unavailable_default_skips_the_native_add(
        int copyStatus,
        int reference,
        int keychainStatus)
    {
        List<nint> released = [];

        OsCredentialStoreResult result = MacOsCredentialStore.WriteToDefaultKeychain(
            (out nint keychainRef) =>
            {
                keychainRef = reference;

                return copyStatus;
            },
            keychainRef =>
            {
                Assert.NotEqual(nint.Zero, keychainRef);

                return keychainStatus;
            },
            released.Add,
            _ => throw new InvalidOperationException("An unavailable keychain cannot accept an add."),
            OsCredentialStoreResult.NotFound);

        Assert.Equal(OsCredentialStoreStatus.Failed, result.Status);

        Assert.Contains("default macOS Keychain", result.Message, StringComparison.Ordinal);

        Assert.Equal(reference == 0 ? [] : new nint[] { reference }, released);
    }

    [Fact]
    public void A_usable_default_is_the_target_and_stays_owned_for_the_write()
    {
        nint target = 42;

        List<nint> released = [];

        OsCredentialStoreResult result = MacOsCredentialStore.WriteToDefaultKeychain(
            (out nint keychainRef) =>
            {
                keychainRef = target;

                return 0;
            },
            keychainRef =>
            {
                Assert.Equal(target, keychainRef);

                return 0;
            },
            released.Add,
            keychainRef =>
            {
                Assert.Equal(target, keychainRef);

                Assert.Empty(released);

                return OsCredentialStoreResult.Ok("synthetic");
            },
            () => throw new InvalidOperationException("The default keychain can accept a write."));

        Assert.Equal(OsCredentialStoreStatus.Ok, result.Status);

        Assert.Equal(target, Assert.Single(released));
    }

    [Fact]
    public void A_missing_default_allows_an_existing_credential_to_be_updated()
    {
        OsCredentialStoreResult updated = OsCredentialStoreResult.Ok("synthetic");

        OsCredentialStoreResult result = MacOsCredentialStore.WriteToDefaultKeychain(
            (out nint keychainRef) =>
            {
                keychainRef = nint.Zero;

                return -25307;
            },
            _ => throw new InvalidOperationException("There is no default reference to verify."),
            _ => throw new InvalidOperationException("There is no default reference to release."),
            _ => throw new InvalidOperationException("An unavailable keychain cannot accept an add."),
            () => updated);

        Assert.Equal(updated, result);
    }
}
