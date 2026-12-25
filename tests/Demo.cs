using SentinelCore.Diagnostics;

namespace SentinelRewind;

// Test-only fixture. Never compiled into the plugin assembly.
internal static class Demo
{
    public static Feature Create(Settings settings)
    {
        var feature = new Feature(settings, () => { }, null, null, null, null, null, null, null, null);
        var at = DateTime.UtcNow;
        // Begin the synthetic session before its first observation.
        feature.History.Clear();
        feature.History.Configure(settings.Policy, at.AddMinutes(-1));
        feature.Dependencies =
        [
            new(Service.SentinelTrain, Availability.Loaded, new Version(1, 0, 0, 0)),
            new(Service.SentinelHub, Availability.Loaded, new Version(1, 0, 0, 0)),
            new(Service.MappingTheRealm, Availability.Loaded, new Version(2, 0, 0, 0)),
            new(Service.SonarPlugin, Availability.Disabled, new Version(1, 0, 0, 0)),
            new(Service.SentinelReset, Availability.Missing, null)
        ];
        var frames = new Frames();
        for (var i = 0; i < 300; i++) frames.Record(i == 100 ? 41.9 : 16.6);
        feature.History.Observe(new(at.AddSeconds(-48), SignalSource.Rewind, Observation: Observation.FrameSample, Performance: frames));
        Add(47, SignalKind.Started);
        Add(42, SignalKind.ReportReceived);
        Add(41, SignalKind.Validated);
        Add(40, SignalKind.QueueCount, 3);
        Add(35, SignalKind.MountRequested);
        Add(32, SignalKind.Mounted);
        Add(30, SignalKind.NavigationRequested);
        Add(24, SignalKind.NavigationFailed);
        Add(18, SignalKind.Recovery);
        Add(12, SignalKind.Stuck);
        Add(9, SignalKind.NavigationRequested);
        Add(3, SignalKind.NavigationSucceeded);
        int page = settings.Page;
        feature.Capture();
        settings.Page = page;
        return feature;

        void Add(int secondsAgo, SignalKind kind, int value = 0) =>
            feature.History.Receive(new(SignalSource.Train, kind, value), at.AddSeconds(-secondsAgo));
    }
}
