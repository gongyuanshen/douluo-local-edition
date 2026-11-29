namespace LocalEdition.Server;

internal sealed class CrossHostWriterLeases : IDisposable
{
    private readonly List<IDisposable> _leases = [];

    internal static CrossHostWriterLeases Acquire(LocalStore primary)
    {
        var owned = new CrossHostWriterLeases();
        var (secondary, paths) = primary.ReadUnsettledProjection(data =>
        {
            var audit = data.FormationReceiptAudit;
            return (audit?.CrossHomeZone is not null, audit?.CrossFoundation?.Zones
                .Where(zone => zone.ZoneId >= 2u).OrderBy(zone => zone.ZoneId).Select(zone => zone.RelativeSavePath).ToArray());
        });
        if (secondary)
            throw new InvalidDataException("A secondary home store must be hosted through its primary zone.");
        if (paths is null) return owned;
        try
        {
            var folder = Path.GetDirectoryName(primary.SavePath)!;
            owned._leases.Add(LocalStore.AcquireWriterLease(CrossWorldStore.DefaultPathForPrimary(primary.SavePath)));
            foreach (var path in paths)
                owned._leases.Add(LocalStore.AcquireWriterLease(Path.Combine(folder, path)));
            return owned;
        }
        catch
        {
            owned.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        for (var i = _leases.Count - 1; i >= 0; i--) _leases[i].Dispose();
        _leases.Clear();
    }
}
