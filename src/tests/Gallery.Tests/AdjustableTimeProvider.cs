namespace Gallery.Tests;

internal sealed class AdjustableTimeProvider(DateTimeOffset utcNow) : TimeProvider
{
    private DateTimeOffset utcNow = utcNow;
    private long timestamp;

    public override DateTimeOffset GetUtcNow() => utcNow;
    public override long GetTimestamp() => timestamp;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public void Advance(TimeSpan elapsed)
    {
        utcNow += elapsed;
        timestamp += elapsed.Ticks;
    }

    public void AdjustUtc(TimeSpan adjustment) => utcNow += adjustment;
}
