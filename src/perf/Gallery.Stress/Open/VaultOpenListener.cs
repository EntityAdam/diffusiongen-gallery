using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Diagnostics;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Infrastructure.Persistence;

namespace Gallery.Stress;

public sealed class VaultOpenListener : IDisposable
{
    private readonly ActivityListener activities;
    private readonly MeterListener meter = new();
    private readonly ConcurrentDictionary<string, object> tags = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<double>> measurements = new();
    public IReadOnlyDictionary<string, object> Tags => tags;

    public VaultOpenListener()
    {
        activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == VaultOpenTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                foreach (var tag in activity.TagObjects)
                    if (tag.Value is not null) tags[tag.Key] = tag.Value;
            }
        };
        ActivitySource.AddActivityListener(activities);
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == CatalogMetrics.MeterName) listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((instrument, value, _, _) => Add(instrument.Name, value));
        meter.SetMeasurementEventCallback<double>((instrument, value, _, _) => Add(instrument.Name, value));
        meter.Start();
    }

    private void Add(string name, double value) => measurements.GetOrAdd(name, _ => new()).Enqueue(value);
    public Dictionary<string, MetricSummary> Metrics() => measurements.ToDictionary(pair => pair.Key, pair =>
    {
        var sorted = pair.Value.Order().ToArray();
        return new MetricSummary(
            Count: sorted.Length,
            Sum: sorted.Sum(),
            P50: sorted[(int)Math.Ceiling(sorted.Length * .5) - 1],
            P95: sorted[(int)Math.Ceiling(sorted.Length * .95) - 1],
            Max: sorted[^1]);
    });
    public void Dispose() { activities.Dispose(); meter.Dispose(); }
}
