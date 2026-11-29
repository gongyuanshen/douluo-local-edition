namespace LocalEdition.Server;

internal sealed class CrossTourneyRuntime
{
    private readonly CrossWorldStore _crossStore;
    internal P3cMultiZoneHost Host { get; }
    internal CrossChampionNoticeService Notices { get; }
    internal PeakArenaService PeakArena { get; }
    internal CrossServerHegemonyService Hegemony { get; }

    internal CrossTourneyRuntime(ZoneRegistry registry)
    {
        _crossStore = registry.CrossStore;
        Host = new P3cMultiZoneHost(registry);
        Notices = new CrossChampionNoticeService(Host);
        PeakArena = new PeakArenaService(Host, Notices);
        Hegemony = new CrossServerHegemonyService(Host, Notices);
    }

    internal void ValidateSources() => ValidateSourcesCore(null, certify: false);

    internal PeakArenaService.VerifiedBattleSources? ValidateSourcesForRestore(PeakArenaService.VerifiedBattleSources? prior) =>
        ValidateSourcesCore(prior, certify: true);

    private PeakArenaService.VerifiedBattleSources? ValidateSourcesCore(PeakArenaService.VerifiedBattleSources? prior, bool certify)
    {
        (object? Version, CrossSaveData? Detached) crossSnapshot = default;
        CrossSaveData ReadCross() => Host.ReadCrossStartupSnapshot(ref crossSnapshot);

        var cross = ReadCross();
        var homes = Host.CaptureValidationHomes();
        SaveData ReuseHome(P3cZoneEntry zone)
        {
            zone.Store.ValidateOwnedAuthority();
            return homes[zone.ZoneId];
        }

        Host.ValidateReceipts(cross, homes);
        Notices.ValidateSourceReceipts(ReadCross());
        var proof = PeakArena.ValidateSourceReceipts(ReadCross(), ReuseHome, prior, certify ? _crossStore.RequireAuthenticatedAuditSnapshot : null);
        Hegemony.ValidateSourceReceipts(ReadCross(), ReuseHome);
        return proof;
    }
}
