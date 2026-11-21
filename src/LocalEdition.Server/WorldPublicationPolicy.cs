using System.Security.Cryptography;
using System.Text;

namespace LocalEdition.Server;

public sealed record WorldPublicationStamp(string ActivationId, ulong CommitSequence, ulong AccountId);
public sealed record WorldPublicationCapture(WorldPublicationStamp Stamp, ReadOnlyMemory<byte> Payload);
public sealed record WorldPublicationState(string Version, string ActivationId, ulong CommitSequence, string Signature);

public static class WorldPublicationPolicy
{
    public const string Version = "world-publication-v1";
    public const string FormationRulesVersion = "formation-receipts-publication-v2";
    internal const string AuthorityVersion = "formation-authority-publication-v2";

    internal static void Validate(SaveData data)
    {
        var authority = data.FormationReceiptAuthority;
        if (data.PublicationState is not { } state)
        {
            if (data.FormationReceiptRulesVersion == FormationRulesVersion || authority?.Version == AuthorityVersion || authority?.PublicationActivationId is not null)
                throw new InvalidDataException("Required publication metadata is missing; restore the explicitly selected complete save/authority pair.");
            return;
        }
        if (state.Version != Version || data.FormationReceiptRulesVersion != FormationRulesVersion ||
            authority is null || authority.Version != AuthorityVersion || !IsActivationId(state.ActivationId) ||
            authority.PublicationActivationId != state.ActivationId || !IsSignature(state.Signature) || authority.StoreIdentity != FormationReceiptPolicy.Identity(data))
            throw new InvalidDataException("Publication policy, activation, independent authority or signature metadata is invalid.");
        var signature = Sign(data, state with { Signature = "" });
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(signature), Convert.FromHexString(state.Signature)))
            throw new InvalidDataException("Publication clock or activation differs from its independent authority.");
    }

    public static WorldPublicationStamp RequireActive(SaveData data)
    {
        FormationReceiptPolicy.Validate(data);
        var state = data.PublicationState ?? throw new InvalidDataException("Publication requires explicit backed-up activation; an ordinary request cannot initialize it.");
        return new(state.ActivationId, state.CommitSequence, 0);
    }

    internal static WorldPublicationStamp ForAccount(SaveData data, ulong accountId)
    {
        Validate(data);
        var state = data.PublicationState ?? throw new InvalidDataException("Publication requires explicit backed-up activation; an ordinary request cannot initialize it.");
        if (accountId == 0 || !data.Accounts.Any(account => account.AccountId == accountId))
            throw new InvalidDataException("Publication capture requires an actual account in this frozen store.");
        return new(state.ActivationId, state.CommitSequence, accountId);
    }

    internal static void Advance(SaveData data)
    {
        Validate(data);
        if (data.PublicationState is not { } state) return; // Explicitly unactivated legacy mode remains unchanged.
        var next = state with { CommitSequence = checked(state.CommitSequence + 1), Signature = "" };
        data.PublicationState = next with { Signature = Sign(data, next) };
    }

    internal static void Initialize(SaveData data, string activationId)
    {
        if (!IsActivationId(activationId) || data.PublicationState is not null || data.FormationReceiptAuthority?.Version != AuthorityVersion ||
            data.FormationReceiptAuthority.PublicationActivationId != activationId || data.FormationReceiptRulesVersion != FormationRulesVersion)
            throw new InvalidDataException("Publication initialization requires a new explicit activation and its matching independent authority.");
        var state = new WorldPublicationState(Version, activationId, 0, "");
        data.PublicationState = state with { Signature = Sign(data, state) };
        Validate(data);
    }

    internal static FormationReceiptAuthority RotateForExplicitRestore(SaveData data)
    {
        _ = RequireActive(data);
        var activationId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var authority = data.FormationReceiptAuthority! with { PublicationActivationId = activationId };
        data.FormationReceiptAuthority = authority;
        data.PublicationState = null;
        Initialize(data, activationId);
        return authority;
    }

    internal static bool IsActivationId(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigit);
    private static bool IsSignature(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static string Sign(SaveData data, WorldPublicationState state)
    {
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Publication signing requires the independently loaded authority.");
        using var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Encoding.ASCII.GetBytes("DL-WORLD-PUBLICATION-CLOCK-V1\0"));
            writer.Write(Encoding.ASCII.GetBytes(Version));
            writer.Write(Convert.FromHexString(FormationReceiptPolicy.Identity(data)));
            writer.Write(Convert.FromHexString(state.ActivationId));
            writer.Write(state.CommitSequence);
        }
        return Convert.ToHexString(HMACSHA256.HashData(authority.SigningKey, memory.ToArray()));
    }
}
