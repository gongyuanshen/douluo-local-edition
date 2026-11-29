namespace LocalEdition.Server;

public sealed partial class LocalStore
{
    // Stable reads use the committed root. If any prelude is due, the original draft owns the entire transaction.
    internal T ResolveShopRead<T>(Func<SaveData, T?> resolve, Func<SaveData, (T Result, bool Changed)> observe,
        Func<SaveData, bool> canTryNoOp) where T : class
    {
        bool changed = true;
        return CommitCore(data =>
        {
            var outcome = observe(data);
            changed = outcome.Changed;
            return outcome.Result;
        }, unchangedShopRead: () => !changed, probeShopRead: Probe);

        (DateTimeOffset? VipAt, DateTimeOffset? DressAt, T? Result) Probe(SaveData data)
        {
            DateTimeOffset? vipAt = null, dressAt = null;
            if (data.TemporaryVipActivation is not null)
            {
                var at = TemporaryVipBusinessTime();
                TemporaryVipService.ValidateBusinessTime(data, at);
                if (TemporaryVipService.HasDue(data, at)) return (at, null, null);
                vipAt = at;
            }

            bool timedDress = data.Accounts.Any(account => account.DressState?.Timed is not null);
            if (timedDress || (vipAt.HasValue && _timedDressClock is not null))
            {
                var at = _timedDressBoundaryAt ?? TimedDressBusinessTime();
                if (timedDress && HasTimedDressExpiry(at)) return (vipAt, at, null);
                dressAt = at;
            }

            return (vipAt, dressAt, canTryNoOp(data) ? resolve(data) : null);
        }
    }
}

