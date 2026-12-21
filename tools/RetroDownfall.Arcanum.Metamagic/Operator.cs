using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Operator
{
    internal sealed class Verifier(string publicKey)
    {
        private readonly MetamagicVerifier _verifier = new(publicKey);

        internal (string Stage, bool Manifest, bool Eligible)? Verify(MetamagicEnvelope envelope, string contract)
        {
            var attestation = _verifier.Verify(envelope, contract);

            return attestation is null ? null : (attestation.Stage, attestation.Binding.Manifest is not null, attestation.Measurement?.Eligible == true);
        }
    }
}
