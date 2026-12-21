using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed partial class LocalStore
{
    // A store is also the isolation boundary for zones with overlapping account IDs.
    private readonly Dictionary<ulong, SoulToolService.PaidHistory> _paidSoulToolHistories = new();

    private SoulToolService.PaidHistory PaidSoulToolHistory(ulong owner)
    {
        if (!_paidSoulToolHistories.TryGetValue(owner, out var history))
            _paidSoulToolHistories.Add(owner, history = new());
        return history;
    }

    // The startup audit must replay every source effect even if an identical proof was already cached.
    // Its detached snapshot carries the store authority; later readers match the exact authority and owner inputs.
    internal void SeedPaidSoulToolHistory(SaveData audited, AccountRecord account, EnterWorldResponse world,
        Action<SoulToolFrozenReceipt> validateSource)
    {
        lock (_paidHistoryGate)
            PaidSoulToolHistory(account.AccountId).Validate(audited, account, world, validateSource);
    }

    // This fixed projection only returns fresh protobuf bytes and never exposes the published graph.
    internal byte[] ReadRecoveryEligibility(PartnerRecoveryService recovery, ulong owner, DLHH.Protocol.Hero.V1.HeroRecoveryMode mode) =>
        ReadPublishedCore(owner, (root, stamp, _) => recovery.EligibilityWire(root, stamp, mode), detachRoot: false);

    internal void ValidatePublishedPaidSoulToolHistory(SaveData root, AccountRecord account, EnterWorldResponse world)
    {
        var capture = _threadCapture;
        if (capture is null || !ReferenceEquals(capture.Store, this) || !ReferenceEquals(capture.Root, root) ||
            IsCurrentThreadInMutation() ||
            !ReferenceEquals(account, root.Accounts.Single(a => a.AccountId == account.AccountId)))
            throw new InvalidOperationException("Recovery history requires the current published capture and its exact account.");
        lock (_paidHistoryGate)
            PaidSoulToolHistory(account.AccountId).Validate(root, account, world);
    }

    internal void ValidateDraftPaidSoulToolHistory(SaveData draft, AccountRecord account, EnterWorldResponse world)
    {
        RequireActiveDraft(draft, "World soul-tool history");
        lock (_paidHistoryGate)
            PaidSoulToolHistory(account.AccountId).Validate(draft, account, world);
    }
}
