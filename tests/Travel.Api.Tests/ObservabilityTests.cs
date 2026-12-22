using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;

namespace Travel.Api.Tests;

[TestClass]
public sealed class ObservabilityTests
{
    [TestMethod]
    public void Runtime_measurements_are_aggregate_and_never_include_private_tags()
    {
        var meter = Observability.Meter;
        var measurements = new ConcurrentDictionary<string, double>();
        var tags = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter == meter && instrument.Name.StartsWith("travel.process.", StringComparison.Ordinal))
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, attributes, _) =>
        {
            measurements[instrument.Name] = value;
            foreach (var tag in attributes) tags.Add(tag.Key);
        });
        listener.SetMeasurementEventCallback<double>((instrument, value, attributes, _) =>
        {
            measurements[instrument.Name] = value;
            foreach (var tag in attributes) tags.Add(tag.Key);
        });
        listener.Start();
        listener.RecordObservableInstruments();

        CollectionAssert.AreEquivalent(new[] { "travel.process.working_set", "travel.process.managed_memory",
            "travel.process.cpu_time", "travel.process.threads" }, measurements.Keys.ToArray());
        Assert.IsTrue(measurements["travel.process.working_set"] > 0);
        Assert.IsTrue(measurements["travel.process.managed_memory"] > 0);
        Assert.IsTrue(measurements.Values.All(value => value >= 0));
        Assert.IsTrue(tags.IsEmpty);
    }
}
