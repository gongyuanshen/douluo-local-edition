using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public static class ResourceRecovery
{
    public const string Version = "personal-resource-recovery-v1";
    // Banxia partnerautoinc.lua: 5 -> 360 seconds/cap100, 8 -> 1800 seconds/cap30, 9 -> 3600 seconds/cap10.
    // The user approved server settlement, preserved partial intervals, no full-state time credit,
    // and explicit clock-rollback errors. RecoveryAnchorMs is the start of the unspent interval.
    private static readonly (uint CurrencyId, ulong Maximum, ulong IntervalMs)[] Rules =
        [(5, 100, 360000), (8, 30, 1800000), (9, 10, 3600000)];

    public static ulong Maximum(uint currencyId) => Rules.Single(rule => rule.CurrencyId == currencyId).Maximum;

    // Legacy world snapshots have no currency9. Only new-role creation or explicit beast migration
    // activates it; LocalStore validates that presence against the save's beast rule version.
    private static IEnumerable<(uint CurrencyId, ulong Maximum, ulong IntervalMs)> ActiveRules(EnterWorldResponse world) =>
        Rules.Where(rule => rule.CurrencyId != 9 || world.Wallet.Baseline.Currencies.Any(currency => currency.CurrencyId == 9));

    // Only new-role creation and the explicit, audited recovery activation call this initializer.
    public static void Initialize(EnterWorldResponse world, DateTimeOffset now)
    {
        world.Ready.ServerTimeMs = checked((ulong)now.ToUnixTimeMilliseconds());
        foreach (var rule in ActiveRules(world))
        {
            var currency = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == rule.CurrencyId);
            currency.RecoveryAnchorMs = currency.Balance >= rule.Maximum ? 0 : world.Ready.ServerTimeMs;
        }
    }

    public static void Validate(EnterWorldResponse world)
    {
        foreach (var rule in ActiveRules(world))
        {
            var currency = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == rule.CurrencyId);
            ValidateCursor(rule.CurrencyId, currency.Balance, currency.RecoveryAnchorMs, world.Ready.ServerTimeMs);
        }
    }

    public static void ValidateCursor(uint currencyId, ulong balance, ulong anchorMs, ulong serverTimeMs)
    {
        var rule = Rules.Single(row => row.CurrencyId == currencyId);
        if (serverTimeMs == 0 || (balance >= rule.Maximum ? anchorMs != 0 : anchorMs == 0 || anchorMs > serverTimeMs))
            throw new InvalidDataException($"Resource {currencyId} balance/anchor is invalid for {Version}; explicit recovery activation or source repair is required.");
    }

    public static bool Settle(EnterWorldResponse world, DateTimeOffset now) => Settle(world, now, currentClock: false);

    // Only real requests use the retryable error. A backdated receipt remains invalid data.
    internal static bool SettleCurrent(EnterWorldResponse world, DateTimeOffset now) => Settle(world, now, currentClock: true);

    private static bool Settle(EnterWorldResponse world, DateTimeOffset now, bool currentClock)
    {
        Validate(world);
        var timestamp = checked((ulong)now.ToUnixTimeMilliseconds());
        if (timestamp < world.Ready.ServerTimeMs)
        {
            if (currentClock)
                throw new DurableClockBehindException("World resource recovery", checked((long)timestamp), checked((long)world.Ready.ServerTimeMs));
            throw new InvalidDataException($"Server time moved backwards from {world.Ready.ServerTimeMs} to {timestamp}; recovery state was not changed.");
        }
        var changed = false;
        foreach (var rule in ActiveRules(world))
        {
            var currency = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == rule.CurrencyId);
            if (currency.Balance >= rule.Maximum) continue;
            var periods = (timestamp - currency.RecoveryAnchorMs) / rule.IntervalMs;
            if (periods == 0) continue;
            currency.Balance += Math.Min(rule.Maximum - currency.Balance, periods);
            currency.RecoveryAnchorMs = currency.Balance == rule.Maximum ? 0 :
                checked(currency.RecoveryAnchorMs + periods * rule.IntervalMs);
            changed = true;
        }
        world.Ready.ServerTimeMs = timestamp;
        return changed;
    }

    // Call after the validated transaction changes either recoverable balance. A zero anchor below
    // cap can occur here only because that transaction just spent a previously full balance.
    public static void AfterMutation(EnterWorldResponse world)
    {
        foreach (var rule in ActiveRules(world))
        {
            var currency = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == rule.CurrencyId);
            if (currency.Balance >= rule.Maximum) currency.RecoveryAnchorMs = 0;
            else if (currency.RecoveryAnchorMs == 0) currency.RecoveryAnchorMs = world.Ready.ServerTimeMs;
        }
    }
}
