using NockMon.Core.Alerts;
using NockMon.Core.Metrics;
using NockMon.Core.Sampling;

namespace NockMon.Core.Tests;

public class AlertTests
{
    private static readonly DateTime T0 = new(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc);

    private static AlertRule Rule(AlertCondition condition, double threshold, int hold = 10, double? hysteresis = null) => new()
    {
        Name = "test", Source = new SystemSeries(SystemMetric.PhysicalUsed), Condition = condition, Threshold = threshold,
        ForSeconds = hold, Hysteresis = hysteresis,
    };

    /// <summary>Feeds one value per second from T0; returns the events with their second.</summary>
    private static List<(int Second, AlertEventKind Kind)> Run(AlertEngine engine, params double[] values)
    {
        var result = new List<(int, AlertEventKind)>();
        for (var s = 0; s < values.Length; s++)
        {
            var value = values[s];
            result.AddRange(engine.Evaluate(_ => value, T0.AddSeconds(s)).Select(e => (s, e.Kind)));
        }
        return result;
    }

    [Fact]
    public void FiresAfterTheHoldTime_IgnoresShorterSpikes()
    {
        var engine = new AlertEngine();
        engine.SetRules([Rule(AlertCondition.Above, 50, hold: 3)]);
        // A 2 s spike, then 4 s above: fires on the 4th second above (held 3 s since it started).
        var events = Run(engine, 10, 60, 60, 10, 60, 60, 60, 60);
        Assert.Equal([(7, AlertEventKind.Fired)], events);
        Assert.Equal(AlertState.Firing, engine.Status()[0].State);
    }

    [Fact]
    public void NoHoldTime_FiresAtOnce()
    {
        var engine = new AlertEngine();
        engine.SetRules([Rule(AlertCondition.Below, 3, hold: 0)]);
        Assert.Equal([(1, AlertEventKind.Fired)], Run(engine, 5, 2));
    }

    [Fact]
    public void Hysteresis_PreventsFlapping_AndResolvedIsOptIn()
    {
        var engine = new AlertEngine();
        var rule = Rule(AlertCondition.Above, 50, hold: 0, hysteresis: 5);
        engine.SetRules([rule]);
        // Fires at 51, stays firing between 45 and 50, clears at 45: silently.
        Assert.Equal([(0, AlertEventKind.Fired)], Run(engine, 51, 49, 46, 52, 45));
        Assert.Equal(AlertState.Normal, engine.Status()[0].State);

        rule.NotifyResolved = true;
        engine.SetRules([rule]); // Delivery option: state kept.
        Assert.Equal([(0, AlertEventKind.Fired), (1, AlertEventKind.Resolved)], Run(engine, 60, 40));
    }

    [Fact]
    public void DefaultHysteresis_IsAFractionOfTheThreshold()
    {
        Assert.Equal(5, Rule(AlertCondition.Above, 100).EffectiveHysteresis);
        Assert.Equal(0.15, Rule(AlertCondition.Below, 3).EffectiveHysteresis, 6);
    }

    [Fact]
    public void Repeats_WhileFiring()
    {
        var engine = new AlertEngine();
        var rule = Rule(AlertCondition.Above, 50, hold: 0);
        rule.RepeatMinutes = 1;
        engine.SetRules([rule]);
        var events = new List<AlertEventKind>();
        for (var s = 0; s <= 150; s++)
            events.AddRange(engine.Evaluate(_ => 80, T0.AddSeconds(s)).Select(e => e.Kind));
        Assert.Equal([AlertEventKind.Fired, AlertEventKind.Repeated, AlertEventKind.Repeated], events); // 0, 60, 120 s.
    }

    [Fact]
    public void MissingValues_ChangeNothing()
    {
        var engine = new AlertEngine();
        engine.SetRules([Rule(AlertCondition.Above, 50, hold: 2)]);
        // Pending at 0; unknown at 1 and 2 (held); still above at 3: fires (held 3 s).
        Assert.Equal([(3, AlertEventKind.Fired)], Run(engine, 60, double.NaN, double.NaN, 60));
        Assert.Empty(Run(engine, double.NaN, double.NaN)); // Firing, unknown: stays firing, no event.
        Assert.Equal(AlertState.Firing, engine.Status()[0].State);
    }

    [Fact]
    public void DisabledOrInvalidRules_StayNormal_AndAConditionChangeStartsOver()
    {
        var engine = new AlertEngine();
        var rule = Rule(AlertCondition.Above, 50, hold: 0);
        engine.SetRules([rule]);
        Run(engine, 60);
        Assert.Equal(AlertState.Firing, engine.Status()[0].State);

        rule.Threshold = 70; // Condition changed: back to normal, fires again on its own terms.
        engine.SetRules([rule]);
        Assert.Equal(AlertState.Normal, engine.Status()[0].State);
        Assert.Equal([(0, AlertEventKind.Fired)], Run(engine, 75));

        rule.Enabled = false;
        engine.SetRules([rule]);
        Assert.Empty(Run(engine, 90));
        Assert.Equal(AlertState.Normal, engine.Status()[0].State);

        var invalid = new AlertRule { Threshold = 1, ForSeconds = 0 }; // No metric.
        engine.SetRules([invalid]);
        Assert.Empty(Run(engine, 5));
    }

    [Fact]
    public void Percentage_OfAReference_FromTheHistory()
    {
        var h = new History.HistoryStore(capacity: 4, scanCapacity: 4, coreCount: 1);
        var source = new FakeSource("volumes",
            new ExternalMetric("C:/free", "C: free", "Free", MetricUnit.Bytes, "C:"),
            new ExternalMetric("C:/total", "C: capacity", "Capacity", MetricUnit.Bytes, "C:")) { Values = [20, 1000] };
        h.AppendSample(new Snapshot { Cores = [new CoreStats()] }, [], null, [new ExternalReading(source, source.Metrics, source.Values, true)]);
        var rule = new AlertRule
        {
            Source = new PluginSeries("Acme.Sensors", "volumes", "C:/free"),
            Reference = new PluginSeries("Acme.Sensors", "volumes", "C:/total"),
            Condition = AlertCondition.Below, Threshold = 3, ForSeconds = 0,
        };
        Assert.Equal(2, AlertEngine.Latest(h, rule), 6); // 20 of 1000.

        var engine = new AlertEngine();
        engine.SetRules([rule]);
        var e = Assert.Single(engine.Evaluate(h, T0));
        Assert.Equal((AlertEventKind.Fired, 2.0), (e.Kind, Math.Round(e.Value, 6)));
        Assert.True(double.IsNaN(AlertEngine.Latest(h, new AlertRule { Source = new PluginSeries("Acme", "x", "nope") })));
    }

    [Fact]
    public void DefaultHoldSeconds_NoneForSlowSources()
    {
        Assert.Equal(0, AlertRule.DefaultHoldSeconds(new PluginSeries("NockMon", "volumes", "C:/free")));
        Assert.Equal(0, AlertRule.DefaultHoldSeconds(new PluginSeries("nockmon", "drives", "x/temperature/0")));
        Assert.Equal(0, AlertRule.DefaultHoldSeconds(new FolderSeries(FolderMetric.Size, @"C:\Temp", true, null, null, false)));
        Assert.Equal(10, AlertRule.DefaultHoldSeconds(new SystemSeries(SystemMetric.Cpu)));
        Assert.Equal(10, AlertRule.DefaultHoldSeconds(new ProcessSeries(ProcessField.Cpu, "chrome")));
        Assert.Equal(10, AlertRule.DefaultHoldSeconds(new PluginSeries("NockMon", "network", "x/receive")));
    }

    [Fact]
    public void Check_RejectsUnusableRules()
    {
        Assert.Null(Rule(AlertCondition.Above, 50).Check());
        Assert.NotNull(new AlertRule().Check());
        Assert.NotNull(new AlertRule { Source = new ProcessSeries(ProcessField.Cpu, " ") }.Check());
        Assert.NotNull(new AlertRule { Source = new SystemSeries(SystemMetric.Cpu), Reference = new SystemSeries(SystemMetric.CommitLimit), Threshold = 150 }.Check());
        Assert.NotNull(new AlertRule { Source = new SystemSeries(SystemMetric.Cpu), Threshold = double.NaN }.Check());
    }

    [Fact]
    public void Store_RoundTrips_RepairsAndSurvivesCorruption()
    {
        var book = new AlertBook
        {
            Alerts =
            [
                new AlertRule
                {
                    Name = "C: almost full", Source = new PluginSeries("NockMon", "volumes", "C:/free"),
                    Reference = new PluginSeries("NockMon", "volumes", "C:/total"), Condition = AlertCondition.Below, Threshold = 3,
                    ForSeconds = 0, Severity = AlertSeverity.Critical, Channels = [AlertChannel.Windows, AlertChannel.Sound],
                },
                new AlertRule { Name = "chrome memory", Source = new ProcessSeries(ProcessField.PrivateBytes, "chrome"), Threshold = 8e9 },
            ],
        };
        var json = AlertStore.Serialize(book);
        Assert.Contains("\"condition\": \"Below\"", json);
        Assert.Contains("\"Sound\"", json);
        Assert.DoesNotContain("effectiveHysteresis", json, StringComparison.OrdinalIgnoreCase);
        var back = AlertStore.Deserialize(json);
        Assert.Equal(2, back.Alerts.Count);
        Assert.Equal(book.Alerts[0].Reference, back.Alerts[0].Reference);
        Assert.Equal((AlertSeverity.Critical, 3.0), (back.Alerts[0].Severity, back.Alerts[0].Threshold));
        Assert.Equal(new ProcessSeries(ProcessField.PrivateBytes, "chrome"), back.Alerts[1].Source);
        Assert.Equal([new ProcessSeries(ProcessField.PrivateBytes, "chrome")], back.Series().OfType<ProcessSeries>());

        var id = Guid.NewGuid();
        var repaired = AlertStore.Repair(AlertStore.Deserialize($$"""
            { "alerts": [ null, { "id": "{{id}}", "name": null, "channels": null, "threshold": 1 },
                          { "id": "{{id}}", "source": { "kind": "system", "metric": "Cpu" }, "threshold": 4 } ] }
            """));
        Assert.Equal(2, repaired.Alerts.Count);
        Assert.NotEqual(repaired.Alerts[0].Id, repaired.Alerts[1].Id);
        Assert.False(repaired.Alerts[0].Enabled); // No metric: kept, disabled.
        Assert.True(repaired.Alerts[1].Enabled);
        Assert.Equal("", repaired.Alerts[0].Name);

        var path = Path.Combine(Path.GetTempPath(), $"nockmon-alerts-{Guid.NewGuid():N}.json");
        try
        {
            var store = new AlertStore(path);
            Assert.Empty(store.Load().Alerts); // Missing.
            store.Save(book);
            Assert.Equal(2, store.Load().Alerts.Count);
            File.WriteAllText(path, "{ not json");
            Assert.Empty(store.Load().Alerts); // Corrupt.
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Units_FollowTheMetricAndTheCpuDisplay()
    {
        var bytes = AlertUnits.For(MetricUnit.Bytes, CpuScale.Machine, 32);
        Assert.Equal("GiB", bytes[0].Label);
        Assert.Equal("MiB", AlertUnits.Best(bytes, 512.0 * 1024 * 1024).Label);
        Assert.Equal("GiB", AlertUnits.Best(bytes, 50.0 * 1024 * 1024 * 1024).Label);
        Assert.Equal("TiB", AlertUnits.Best(bytes, 3.0 * 1024 * 1024 * 1024 * 1024).Label);
        Assert.Equal("MiB", AlertUnits.Best(bytes, 1000).Label); // Below every unit: the smallest.

        var cpu = AlertUnits.For(MetricUnit.Cpu, CpuScale.Machine, 32);
        Assert.Equal(("% of total", 0.32), (cpu[0].Label, cpu[0].Factor)); // 50 % of 32 CPUs = 16 CPUs.
        Assert.Equal("logical CPUs", AlertUnits.For(MetricUnit.Cpu, CpuScale.Cpus, 32)[0].Label);
        Assert.Equal("°C", Assert.Single(AlertUnits.For(MetricUnit.Celsius, CpuScale.Machine, 1)).Label);
    }

    [Fact]
    public void Log_KeepsTheNewestFirst_CappedAndPersisted()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nockmon-alert-log-{Guid.NewGuid():N}.json");
        try
        {
            var log = new AlertLog(path);
            var changes = 0;
            log.Changed += () => changes++;
            for (var i = 0; i < AlertLog.Capacity + 5; i++)
                log.Add(new AlertLogEntry(T0.AddSeconds(i), Guid.Empty, $"a{i}", AlertEventKind.Fired, AlertSeverity.Info, "m"));
            Assert.Equal(AlertLog.Capacity, log.Entries.Count);
            Assert.Equal($"a{AlertLog.Capacity + 4}", log.Entries[0].Name);
            Assert.Equal(AlertLog.Capacity + 5, changes);

            var reloaded = new AlertLog(path);
            reloaded.Load();
            Assert.Equal(log.Entries.Select(e => e.Name), reloaded.Entries.Select(e => e.Name));
            reloaded.Clear();
            Assert.Empty(reloaded.Entries);
            File.WriteAllText(path, "garbage");
            reloaded.Load();
            Assert.Empty(reloaded.Entries);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AgentIds_RoundTripTheAlertSeries()
    {
        SeriesRef[] all =
        [
            new SystemSeries(SystemMetric.PhysicalTotal), new CoreSeries(CoreMetric.Usage, 3), new ProcessSeries(ProcessField.Cpu, "chrome; msedge*"),
            new ObjectTypeSeries("Token", ObjectTypeMetric.Handles),
        ];
        foreach (var series in all)
        {
            var (id, target) = Agents.MetricIds.FromSeries(series);
            Assert.Equal(series, Agents.MetricIds.ToSeries(id, target, [], 8));
        }
        Assert.Equal(("plugin.NockMon/volumes/C:/free", (string?)null), Agents.MetricIds.FromSeries(new PluginSeries("NockMon", "volumes", "C:/free")));
    }

    [Fact]
    public void PhysicalTotal_IsRecorded()
    {
        var h = new History.HistoryStore(capacity: 4, scanCapacity: 4, coreCount: 1);
        var snapshot = new Snapshot { Cores = [new CoreStats()] };
        snapshot.System.PhysicalTotal = 64L << 30;
        snapshot.System.PhysicalAvailable = 16L << 30;
        h.AppendSample(snapshot, [], null, []);
        var rule = new AlertRule
        {
            Source = new SystemSeries(SystemMetric.PhysicalAvailable), Reference = new SystemSeries(SystemMetric.PhysicalTotal),
            Condition = AlertCondition.Below, Threshold = 10,
        };
        Assert.Equal(25, AlertEngine.Latest(h, rule), 3);
    }

    [Fact]
    public void Suggestions_PercentagesForSpaceAndMemory_CurrentValueOtherwise()
    {
        var drive = AlertSuggestions.For(new PluginSeries("NockMon", "volumes", "D:/used"), 5e11);
        Assert.Equal((new PluginSeries("NockMon", "volumes", "D:/free"), new PluginSeries("NockMon", "volumes", "D:/total")), (drive.Source, drive.Reference));
        Assert.Equal((AlertCondition.Below, 10.0, 0), (drive.Condition, drive.Threshold, drive.ForSeconds));

        var memory = AlertSuggestions.For(new SystemSeries(SystemMetric.PhysicalUsed), 1e10);
        Assert.Equal(new SystemSeries(SystemMetric.PhysicalTotal), memory.Reference);
        Assert.Equal(AlertCondition.Below, memory.Condition);

        var cpu = AlertSuggestions.For(new ProcessSeries(ProcessField.Cpu, "chrome"), 0.372);
        Assert.Equal((AlertCondition.Above, 0.38, 10, (SeriesRef?)null), (cpu.Condition, cpu.Threshold, cpu.ForSeconds, cpu.Reference));
        Assert.Equal(13000, AlertSuggestions.RoundUp(12345), 6);
        Assert.Equal(38, AlertSuggestions.RoundUp(37.2), 6);
        Assert.Null(AlertSuggestions.For(new SystemSeries(SystemMetric.Cpu), double.NaN).Check());
    }

    [Fact]
    public void ReviewFixes_ChannelsRequired_FiringCount_ExactAgentUnits_Volumes()
    {
        Assert.NotNull(new AlertRule { Source = new SystemSeries(SystemMetric.Cpu), Channels = [] }.Check());

        var engine = new AlertEngine();
        engine.SetRules([Rule(AlertCondition.Above, 50, hold: 0), Rule(AlertCondition.Above, 90, hold: 0)]);
        Assert.Same(engine.Evaluate(_ => 10, T0), engine.Evaluate(_ => 10, T0)); // Nothing fired: the shared empty list.
        Run(engine, 60);
        Assert.Equal(1, engine.FiringCount);

        // Agent thresholds round-trip exactly (a rounded one would reset the alert on update_alert).
        var bytes = 12_345_678.0;
        Assert.Equal(bytes, Agents.AgentUnits.FromAgent(MetricUnit.Bytes, Agents.AgentUnits.ToAgentExact(MetricUnit.Bytes, bytes)), 6);

        var metrics = DriveSpaceSource.MetricsOf("D:", "Data").Concat(DriveSpaceSource.MetricsOf("E:", "")).ToList();
        Assert.Equal(["D:/free", "D:/used", "D:/total", "E:/free", "E:/used", "E:/total"], metrics.Select(m => m.Id));
        Assert.Equal([("D:", "Data (D:)"), ("E:", "Local disk (E:)")], DriveSpaceSource.Volumes(metrics));
    }

    // ---- Windowed modes ----

    private static (DateTime[] Times, float[] Values) Line(int minutes, Func<int, float> valueAt, int stepSeconds = 30)
    {
        var n = minutes * 60 / stepSeconds + 1;
        return (Enumerable.Range(0, n).Select(i => T0.AddSeconds(i * stepSeconds)).ToArray(),
            Enumerable.Range(0, n).Select(i => valueAt(i * stepSeconds)).ToArray());
    }

    [Fact]
    public void Average_OverTheWindowOnly()
    {
        // 20 min at 100, then 10 min at 10: the 10-minute average is 10, the 30-minute one ~70.5.
        var (times, values) = Line(30, s => s <= 20 * 60 ? 100 : 10);
        Assert.Equal(10, AlertEngine.Aggregate(times, values, AlertValueMode.Average, 9, 0), 3);
        Assert.InRange(AlertEngine.Aggregate(times, values, AlertValueMode.Average, 30, 0), 70, 71); // 41 samples at 100, 20 at 10.
    }

    [Fact]
    public void Projected_ExtendsTheTrend()
    {
        // Free space falling 1 GB a minute from 100 GB: in 60 min, 100 - 30 - 60 = 10 GB.
        const float Gb = 1e9f;
        var (times, values) = Line(30, s => 100 * Gb - s / 60f * Gb);
        Assert.Equal(10 * Gb, AlertEngine.Aggregate(times, values, AlertValueMode.Projected, 30, 60), 10 * Gb * 1e-4);
        // Flat: projects the level.
        var (_, flat) = Line(30, _ => 42);
        Assert.Equal(42, AlertEngine.Aggregate(times, flat, AlertValueMode.Projected, 30, 600), 3);
    }

    [Fact]
    public void Windowed_UnknownUntilTheWindowIsMostlyCovered_SkipsGaps()
    {
        var (times, values) = Line(10, _ => 5);
        Assert.True(double.IsNaN(AlertEngine.Aggregate(times, values, AlertValueMode.Average, 30, 0))); // 10 of 30 min.
        Assert.Equal(5, AlertEngine.Aggregate(times, values, AlertValueMode.Average, 12, 0), 3); // 10 of 12: >= 80 %.
        values[3] = float.NaN; // A missing sample changes nothing.
        values[^1] = float.NaN; // Nor a missing latest one: the window ends at the last known sample.
        Assert.Equal(5, AlertEngine.Aggregate(times, values, AlertValueMode.Average, 10, 0), 3);
        Assert.True(double.IsNaN(AlertEngine.Aggregate(times, values.Select(_ => float.NaN).ToArray(), AlertValueMode.Average, 10, 0)));
    }

    [Fact]
    public void Windowed_FromHistory_AsPercentage()
    {
        // 25 one-minute samples, used memory rising 1 % a minute of 100: average of the last 10 min, projection 10 min ahead.
        var h = new History.HistoryStore(64, 8, 1);
        for (var m = 0; m <= 24; m++)
        {
            var s = new Snapshot { Cores = [new CoreStats()], WallTimeUtc = T0.AddMinutes(m) };
            (s.System.PhysicalAvailable, s.System.PhysicalTotal) = (150 - m, 200); // Used: 50 + m, of 200: 25 % + 0.5 % a minute.
            h.AppendSample(s, []);
        }
        var rule = new AlertRule
        {
            Source = new SystemSeries(SystemMetric.PhysicalUsed), Reference = new SystemSeries(SystemMetric.PhysicalTotal),
            Mode = AlertValueMode.Average, WindowMinutes = 10, Threshold = 50,
        };
        var engine = new AlertEngine();
        Assert.Equal(34.5, engine.Value(h, rule), 3); // Minutes 14..24: 64..74 of 200.
        rule.Mode = AlertValueMode.Projected;
        rule.HorizonMinutes = 10;
        Assert.Equal(42, engine.Value(h, rule), 3);
        rule.Mode = AlertValueMode.Latest;
        Assert.Equal(37, engine.Value(h, rule), 3);
    }

    [Fact]
    public void Windowed_Check_AndModeChangeResetsState()
    {
        Assert.NotNull(new AlertRule { Source = new SystemSeries(SystemMetric.Cpu), Mode = AlertValueMode.Average, WindowMinutes = 0 }.Check());
        Assert.NotNull(new AlertRule { Source = new SystemSeries(SystemMetric.Cpu), Mode = AlertValueMode.Projected, HorizonMinutes = 0 }.Check());
        Assert.Null(new AlertRule { Source = new SystemSeries(SystemMetric.Cpu), Mode = AlertValueMode.Projected }.Check());
        Assert.Equal(AlertRule.DefaultTrendMinutes, new AlertRule { Mode = AlertValueMode.Projected }.EffectiveWindowMinutes);

        var engine = new AlertEngine();
        var rule = Rule(AlertCondition.Above, 50, hold: 0);
        engine.SetRules([rule]);
        Run(engine, 60);
        Assert.Equal(AlertState.Firing, engine.Status()[0].State);
        rule.Mode = AlertValueMode.Average;
        engine.SetRules([rule]);
        Assert.Equal(AlertState.Normal, engine.Status()[0].State);
    }

    [Fact]
    public void Windowed_RoundTripsThroughTheStore()
    {
        var book = new AlertBook { Alerts = [new AlertRule { Source = new SystemSeries(SystemMetric.Cpu), Mode = AlertValueMode.Projected, WindowMinutes = 45, HorizonMinutes = 180 }] };
        var back = AlertStore.Deserialize(AlertStore.Serialize(book)).Alerts[0];
        Assert.Equal((AlertValueMode.Projected, (int?)45, 180), (back.Mode, back.WindowMinutes, back.HorizonMinutes));
    }

    [Fact]
    public void Windowed_GapOrClockSetBack_NoMixedWindow()
    {
        // 30 min of samples with a 10-minute hole (sleep): over 20 % of the window, no value.
        var (times, values) = Line(30, _ => 5);
        for (var i = 0; i < values.Length; i++)
        {
            if (times[i] > T0.AddMinutes(10) && times[i] < T0.AddMinutes(20))
                values[i] = float.NaN;
        }
        Assert.True(double.IsNaN(AlertEngine.Aggregate(times, values, AlertValueMode.Average, 30, 0)));

        // Clock set back 1 h at minute 20: older samples (now "in the future" of the newer ones) are not mixed in.
        var (t2, v2) = Line(30, s => s < 20 * 60 ? 1000 : 5);
        for (var i = 0; i < t2.Length; i++)
        {
            if (t2[i] >= T0.AddMinutes(20))
                t2[i] = t2[i].AddHours(-1);
        }
        Assert.True(double.IsNaN(AlertEngine.Aggregate(t2, v2, AlertValueMode.Average, 30, 0))); // 10 min of a 30-min window.
        Assert.Equal(5, AlertEngine.Aggregate(t2, v2, AlertValueMode.Average, 10, 0), 3);
    }

    [Fact]
    public void Store_UnreadableFile_KeptAside()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nockmon-alerts-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{ "alerts": [ { "mode": "Sideways" } ] }""");
            Assert.Empty(new AlertStore(path).Load().Alerts);
            Assert.Equal(File.ReadAllText(path), File.ReadAllText(path + ".unreadable"));
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".unreadable");
        }
    }
}