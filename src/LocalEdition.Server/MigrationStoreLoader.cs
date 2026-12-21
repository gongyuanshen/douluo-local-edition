namespace LocalEdition.Server;

internal static class MigrationStoreLoader
{
    internal static LocalStore OpenForMigration(string savePath, TimeProvider? timeProvider = null)
    {
        var store = LocalStore.Open(savePath);
        BindMigrationClocks(store, timeProvider ?? TimeProvider.System);
        return store;
    }

    internal static LocalStore OpenForMigration(string savePath, DateTimeOffset now) =>
        OpenForMigration(savePath, CreateFixedClock(now));

    internal static TimeProvider CreateFixedClock(DateTimeOffset now) => new FixedMigrationClock(now);

    internal static void BindTemporaryVipClock(LocalStore store, TimeProvider? timeProvider = null) =>
        store.BindTemporaryVipClock(timeProvider ?? TimeProvider.System);

    internal static void BindMigrationClocks(LocalStore store, TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        store.BindTemporaryVipClock(clock);
        store.BindTimedDressClock(clock, static (data, at) =>
        {
            if (DressService.HasTimedDue(data, at))
                throw new InvalidDataException("Unexpected due timed dress inside offline migration.");
        });
    }

    private sealed class FixedMigrationClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
