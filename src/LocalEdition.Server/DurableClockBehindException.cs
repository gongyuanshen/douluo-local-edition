namespace LocalEdition.Server;

public sealed class DurableClockBehindException(string feature, long observedAtMs, long durableAtMs)
    : InvalidOperationException(FormattableString.Invariant(
        $"{feature} clock is behind a committed observation: current UTC Unix ms {observedAtMs}, required {durableAtMs}."))
{
    public string Feature { get; } = feature;
    public long ObservedAtMs { get; } = observedAtMs;
    public long DurableAtMs { get; } = durableAtMs;

    internal static void ThrowIfBehind(string feature, long observedAtMs, long durableAtMs)
    {
        if (observedAtMs < durableAtMs)
            throw new DurableClockBehindException(feature, observedAtMs, durableAtMs);
    }
}
