using System.Reactive.Linq;
using HardwareTest.Core.Runs;
using HardwareTest.Features.Presentation;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using HardwareTest.Widgets.MeasurementPlot;
using HardwareTest.Widgets.Presentation;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

/// Live chart chrome: no auto-open, per-metric buffers, out-of-band warns without stealing focus.
public sealed class Phase16PresentationChromeTests
{
    private static HierarchyStepViewModel Leaf(string name = "Acquire", string? path = null)
        => new(new OpenTapStepNode
        {
            Id = name,
            Name = name,
            Path = path ?? $"Suite/{name}",
        });

    private static MeasurementSampleEvent Timeseries(
        string metric,
        double value,
        DateTimeOffset? timestamp = null,
        double? low = null,
        double? high = null)
        => new(
            metric,
            0,
            value,
            timestamp ?? DateTimeOffset.UtcNow,
            DisplayRole: "timeseries",
            LimitLow: low,
            LimitHigh: high);

    [Fact]
    public void Timeseries_selection_preserves_chart_availability_and_selected_buffer()
    {
        var live = new LivePresentationViewModel();
        Assert.False(live.HasChartData);
        Assert.False(live.OfferOpenChart);
        Assert.Empty(live.FocusTrendTip);

        var step = Leaf();
        _ = live.ApplySample(Timeseries("VDC", 1.0), step.Path, null, selectedStep: null);

        Assert.True(live.HasChartData);
        Assert.True(live.OfferOpenChart);

        live.RefreshChrome(step);
        Assert.Equal(step.Path, live.SelectedSeries?.Key.StepPath);
        Assert.Equal(1, live.PlotYsLength);
        Assert.False(live.HasChartAttention);
        Assert.Contains("Open Chart", live.FocusTrendTip, StringComparison.Ordinal);
        Assert.True(live.HasChartData);
    }

    [Fact]
    public void Out_of_band_gauge_without_a_series_does_not_offer_an_unrelated_chart()
    {
        var live = new LivePresentationViewModel();
        var acquire = Leaf("Acquire", "Suite/Acquire");
        var mean = Leaf("Mean", "Suite/Mean");
        _ = live.ApplySample(Timeseries("VDC", 1.0, low: 0.5, high: 2.0), acquire.Path, null, acquire);
        _ = live.ApplySample(
            new MeasurementSampleEvent(
                "VDC.mean",
                0,
                0.5,
                DateTimeOffset.UtcNow,
                DisplayRole: "passband",
                LimitLow: 1.0,
                LimitHigh: 2.0),
            mean.Path,
            null,
            mean);

        Assert.Contains(live.PresentationTiles, t => t.IsOutOfBand);
        Assert.False(live.HasChartData);
        Assert.False(live.HasChartAttention);
        Assert.Empty(live.FocusTrendTip);
    }

    [Fact]
    public void Repeated_marker_timeseries_keep_dbm_and_dbv_values_and_bounds_separate()
    {
        var live = new LivePresentationViewModel { SelectedTimeWindow = ChartTimeWindow.All };
        var step = Leaf();
        var time = DateTimeOffset.UtcNow;
        var dbm = Timeseries("MarkerY", -32, time, low: -55, high: -20) with { Unit = "dBm" };
        _ = live.ApplySample(dbm, step.Path, null, step);
        _ = live.ApplySample(dbm with { Unit = "dBV", Value = -46, LimitLow = -60, LimitHigh = -22, Timestamp = time.AddSeconds(1) }, step.Path, null, step);
        _ = live.ApplySample(dbm with { Value = -31, Timestamp = time.AddSeconds(2) }, step.Path, null, step);

        Assert.Equal(2, live.AvailableSeries.Count);
        live.SelectedSeries = Assert.Single(live.AvailableSeries, series => series.Unit == "dBV");
        Assert.Equal("dBV", live.PlotYLabel);
        Assert.Equal(-60, live.PlotLimitLow);
        Assert.Equal(-46, Assert.Single(live.PlotYs.Take(live.PlotYsLength)));
        live.SelectedSeries = Assert.Single(live.AvailableSeries, series => series.Unit == "dBm");
        Assert.Equal("dBm", live.PlotYLabel);
        Assert.Equal(-55, live.PlotLimitLow);
        Assert.Equal(new[] { -32.0, -31.0 }, live.PlotYs.Take(live.PlotYsLength));
    }

    [Fact]
    public void Distinct_metrics_do_not_share_a_buffer()
    {
        var live = new LivePresentationViewModel();
        var step = Leaf();
        var t0 = DateTimeOffset.UtcNow;
        _ = live.ApplySample(Timeseries("VDC", 1.0, t0), step.Path, null, step);
        _ = live.ApplySample(Timeseries("IDC", 0.2, t0.AddSeconds(1)), step.Path, null, step);

        Assert.Equal(2, live.AvailableSeries.Count);
        Assert.Contains(live.AvailableSeries, s => s.Key.MetricKey == "VDC");
        Assert.Contains(live.AvailableSeries, s => s.Key.MetricKey == "IDC");

        live.CompareMetrics = true;
        var comparison = Assert.IsType<LiveSeriesSnapshot>(Assert.Single(live.AvailableSeries, series => series.Comparison is not null).Comparison);
        Assert.Equal("VDC", comparison.Key.MetricKey);
        Assert.Equal(1.0, comparison.Ys[0]);
        Assert.Equal("IDC", live.SelectedSeries?.Key.MetricKey);

        live.RefreshChrome(Leaf("No waveform"));
        Assert.False(live.HasChartData);
        Assert.False(live.ShowComparisonCharts);
        Assert.Empty(live.AvailableSeries);

        live.RefreshChrome(step);
        Assert.True(live.ShowComparisonCharts);
        _ = Assert.Single(live.AvailableSeries, series => series.Comparison is not null);
    }

    [Fact]
    public void Caps_live_series_at_eight_and_keeps_buffers_when_chrome_refreshes()
    {
        var live = new LivePresentationViewModel();
        var step = Leaf();
        var t0 = DateTimeOffset.UtcNow;
        for (var i = 0; i < 9; i++)
        {
            _ = live.ApplySample(Timeseries($"M{i}", i, t0.AddSeconds(i)), step.Path, null, step);
        }

        Assert.Equal(LivePresentationViewModel.MaximumLiveSeries, live.AvailableSeries.Count);
        Assert.DoesNotContain(live.AvailableSeries, s => s.Key.MetricKey == "M0");
        Assert.Contains(live.AvailableSeries, s => s.Key.MetricKey == "M8");

        live.RefreshChrome(step);
        Assert.True(live.HasChartData);
        Assert.Equal(LivePresentationViewModel.MaximumLiveSeries, live.AvailableSeries.Count);
    }

    [Fact]
    public void Additional_samples_do_not_lock_metric_to_the_combo_item()
    {
        var live = new LivePresentationViewModel();
        var acquire = Leaf("Acquire", "Suite/Acquire");
        var mean = Leaf("Mean", "Suite/Mean");
        var t0 = DateTimeOffset.UtcNow;
        _ = live.ApplySample(Timeseries("VDC", 1.0, t0), acquire.Path, null, acquire);
        _ = live.ApplySample(Timeseries("VDC", 1.1, t0.AddSeconds(1)), acquire.Path, null, acquire);
        _ = live.ApplySample(Timeseries("VDC", 1.2, t0.AddSeconds(2)), mean.Path, null, mean);

        Assert.Equal("Suite/Mean", live.SelectedSeries?.Key.StepPath);

        _ = live.ApplySample(Timeseries("VDC", 1.3, t0.AddSeconds(3)), acquire.Path, null, mean);
        _ = live.ApplySample(Timeseries("VDC", 1.4, t0.AddSeconds(4)), mean.Path, null, mean);
        Assert.Equal("Suite/Mean", live.SelectedSeries?.Key.StepPath);
        Assert.Same(Assert.Single(live.AvailableSeries), live.SelectedSeries);
    }

    [Fact]
    public void SelectSeries_locks_until_a_later_user_pick()
    {
        var live = new LivePresentationViewModel();
        var acquire = Leaf("Acquire", "Suite/Acquire");
        var mean = Leaf("Mean", "Suite/Mean");
        var t0 = DateTimeOffset.UtcNow;
        _ = live.ApplySample(Timeseries("VDC", 1.0, t0), acquire.Path, null, acquire);
        _ = live.ApplySample(Timeseries("IDC", 0.2, t0.AddSeconds(1)), acquire.Path, null, acquire);
        var acquireItem = live.AvailableSeries.First(s => s.Key.MetricKey == "VDC");
        _ = live.SelectSeriesCommand.Execute(acquireItem).Subscribe();

        Assert.Equal("Suite/Acquire", live.SelectedSeries?.Key.StepPath);

        _ = live.ApplySample(Timeseries("VDC", 1.5, t0.AddSeconds(2)), mean.Path, null, acquire);
        Assert.Equal("VDC", live.SelectedSeries?.Key.MetricKey);

        live.SelectedSeries = live.AvailableSeries.First(s => s.Key.MetricKey == "IDC");
        _ = live.ApplySample(Timeseries("VDC", 1.6, t0.AddSeconds(3)), acquire.Path, null, acquire);
        Assert.Equal("IDC", live.SelectedSeries?.Key.MetricKey);
    }

    [Fact]
    public void Changing_time_window_republishes_the_snapshot()
    {
        var live = new LivePresentationViewModel();
        var step = Leaf();
        var t0 = DateTimeOffset.UtcNow;
        _ = live.ApplySample(Timeseries("VDC", 1.0, t0), step.Path, null, step);
        _ = live.ApplySample(Timeseries("VDC", 1.5, t0.AddSeconds(40)), step.Path, null, step);

        Assert.Equal(1, live.PlotYsLength);
        live.SelectedTimeWindow = ChartTimeWindow.All;
        Assert.Equal(2, live.PlotYsLength);
    }

    [Fact]
    public void PlaceCursor_snaps_to_nearest_sample_and_pauses_follow_live()
    {
        var live = new LivePresentationViewModel();
        var step = Leaf();
        var t0 = DateTimeOffset.UtcNow;
        _ = live.ApplySample(Timeseries("VDC", 1.0, t0, low: 0, high: 2), step.Path, null, step);
        _ = live.ApplySample(Timeseries("VDC", 1.5, t0.AddSeconds(1), low: 0, high: 2), step.Path, null, step);
        live.SelectedTimeWindow = ChartTimeWindow.All;

        live.PlaceCursor(0.2);

        Assert.True(live.HasCursor);
        Assert.False(live.FollowLive);
        Assert.Equal(0.0, live.CursorX);
        Assert.Equal("Readout", live.ChartAgeText);
        Assert.Equal("1", live.ChartValueText);
        Assert.Equal(SeriesTimingChrome.FormatElapsed(0), live.ChartElapsedText);
        Assert.Contains("Within", live.ChartBandText, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaceCursor_resnaps_when_sample_window_drops_the_point()
    {
        var live = new LivePresentationViewModel();
        var step = Leaf();
        var t0 = DateTimeOffset.UtcNow;
        _ = live.ApplySample(Timeseries("VDC", 1.0, t0), step.Path, null, step);
        _ = live.ApplySample(Timeseries("VDC", 1.5, t0.AddSeconds(40)), step.Path, null, step);
        live.SelectedTimeWindow = ChartTimeWindow.All;
        live.PlaceCursor(0.0);
        Assert.Equal(0.0, live.CursorX);
        Assert.DoesNotContain("1.5", live.ChartValueText, StringComparison.Ordinal);

        live.SelectedTimeWindow = ChartTimeWindow.ThirtySeconds;

        Assert.True(live.HasCursor);
        Assert.Equal(40.0, live.CursorX);
        Assert.Contains("1.5", live.ChartValueText, StringComparison.Ordinal);
        Assert.False(live.FollowLive);
    }

    [Fact]
    public void ResetForRun_drops_cursor_and_resumes_follow_live()
    {
        var live = new LivePresentationViewModel();
        var step = Leaf();
        _ = live.ApplySample(Timeseries("VDC", 1.0), step.Path, null, step);
        live.PlaceCursor(0.0);
        Assert.True(live.HasCursor);
        Assert.False(live.FollowLive);

        live.ResetForRun();

        Assert.False(live.HasCursor);
        Assert.True(live.FollowLive);
        Assert.Equal(0, live.PlotYsLength);
        Assert.False(live.HasChartData);
        Assert.False(live.HasChartAttention);
        Assert.False(live.OfferOpenChart);
        Assert.Empty(live.FocusTrendTip);
        Assert.Empty(live.AvailableSeries);
        Assert.Null(live.SelectedSeries);
    }

    [Fact]
    public void FollowLive_off_without_a_cursor_survives_a_publish()
    {
        var live = new LivePresentationViewModel();
        var step = Leaf();
        _ = live.ApplySample(Timeseries("VDC", 1.0), step.Path, null, step);
        live.FollowLive = false;
        Assert.False(live.HasCursor);

        _ = live.ApplySample(Timeseries("VDC", 1.5, DateTimeOffset.UtcNow.AddSeconds(1)), step.Path, null, step);

        Assert.False(live.HasCursor);
        Assert.False(live.FollowLive);
    }

    [Fact]
    public void ApplyEvent_does_not_replace_cursor_toolbar()
    {
        var live = new LivePresentationViewModel();
        var step = Leaf();
        var t0 = DateTimeOffset.UtcNow;
        _ = live.ApplySample(Timeseries("VDC", 1.0, t0), step.Path, null, step);
        _ = live.ApplySample(Timeseries("VDC", 1.5, t0.AddSeconds(1)), step.Path, null, step);
        live.SelectedTimeWindow = ChartTimeWindow.All;
        live.PlaceCursor(0.0);
        var value = live.ChartValueText;
        var elapsed = live.ChartElapsedText;
        var eventLabel = live.ChartEventLabel;

        live.ApplyEvent(new MeasurementEventMark("cfg", 1000, "bit2", 4, step.Path));

        Assert.Equal(value, live.ChartValueText);
        Assert.Equal(elapsed, live.ChartElapsedText);
        Assert.Equal(eventLabel, live.ChartEventLabel);
        Assert.Equal("Readout", live.ChartAgeText);
        Assert.NotEqual("cfg:bit2", live.ChartEventLabel);
        _ = Assert.Single(live.Events);
    }

    [Fact]
    public void ClearCursor_restores_latest_sample_toolbar()
    {
        var live = new LivePresentationViewModel();
        var step = Leaf();
        var t0 = DateTimeOffset.UtcNow;
        _ = live.ApplySample(Timeseries("VDC", 1.0, t0), step.Path, null, step);
        _ = live.ApplySample(Timeseries("VDC", 2.0, t0.AddSeconds(1)), step.Path, null, step);
        live.SelectedTimeWindow = ChartTimeWindow.All;
        live.PlaceCursor(0.0);
        Assert.True(live.HasCursor);

        live.ClearCursor();

        Assert.False(live.HasCursor);
        Assert.True(live.FollowLive);
        Assert.Contains("2", live.ChartValueText, StringComparison.Ordinal);
        Assert.DoesNotContain("Readout", live.ChartAgeText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResetView_clears_cursor()
    {
        var live = new LivePresentationViewModel();
        var step = Leaf();
        _ = live.ApplySample(Timeseries("VDC", 1.0), step.Path, null, step);
        live.PlaceCursor(0.0);
        Assert.True(live.HasCursor);

        await live.ResetViewCommand.ExecuteAsync();
        Assert.False(live.HasCursor);
        Assert.True(live.FollowLive);
    }

    [Fact]
    public async Task ResetView_restores_follow_live()
    {
        var live = new LivePresentationViewModel
        {
            FollowLive = false
        };
        await live.ResetViewCommand.ExecuteAsync();
        Assert.True(live.FollowLive);
    }

    [Fact]
    public void Sample_window_labels_describe_the_data_filter()
    {
        Assert.Equal("Last 30 sec", ChartTimeWindow.ThirtySeconds.Label);
        Assert.Equal("Last 2 min", ChartTimeWindow.TwoMinutes.Label);
        Assert.Equal("All buffered samples", ChartTimeWindow.All.Label);
        Assert.Equal(
            new[] { ChartTimeWindow.ThirtySeconds, ChartTimeWindow.TwoMinutes, ChartTimeWindow.All },
            ChartTimeWindow.AllWindows);
    }

    [Fact]
    public void Capture_resets_split_both_live_and_saved_in_source_order()
    {
        var rows = new[] { Capture(0, 0, 1), Capture(1, 1, 2), Capture(0, 2, 3), Capture(1, 3, 4) };
        var live = new LivePresentationViewModel { SelectedTimeWindow = ChartTimeWindow.All };
        var saved = PresentationRoleMap.BuildFromStoredSamples(rows);
        _ = live.ApplyCaptureSamples(rows.Select(MeasurementSampleEvent.FromStored).ToArray(), null);

        Assert.Equal(2, saved.Count);
        Assert.Equal(2, live.AvailableSeries.Count);
        for (var i = 0; i < saved.Count; i++)
        {
            live.SelectedSeries = live.AvailableSeries.Single(item => item.Key.Segment == i);
            Assert.Equal(saved[i].Xs, live.PlotXs[..live.PlotYsLength]);
            Assert.Equal(saved[i].Ys, live.PlotYs[..live.PlotYsLength]);
        }
        Assert.Equal([0.002, 0.003], saved[1].Xs);
    }

    [Fact]
    public void Explicit_capture_keeps_missing_coordinates_and_bounds_with_their_original_rows()
    {
        var rows = new[] { Capture(0, 0, 1), Capture(null, null, double.NaN), Capture(8, 20, 4) };
        foreach (var row in rows) row.CaptureId = "acquisition-1";
        var live = new LivePresentationViewModel();
        var saved = Assert.Single(PresentationRoleMap.BuildFromStoredSamples(rows));
        _ = live.ApplyCaptureSamples(rows.Select(MeasurementSampleEvent.FromStored).ToArray(), null);

        Assert.Equal(PlotAxisKind.Order, live.PlotAxis.Kind);
        Assert.Equal(live.PlotAxis, saved.Axis);
        Assert.Equal([1.0, 2.0, 3.0], saved.Xs);
        Assert.Equal(saved.Ys, live.PlotYs[..live.PlotYsLength]);
        Assert.True(double.IsNaN(saved.Ys[1]));
        live.PlaceCursor(2);
        Assert.Equal(1, live.CursorX);
        Assert.Equal("Lower 0 V", live.ChartLowerText);
        Assert.Equal("Upper 2 V", live.ChartUpperText);
    }

    [Fact]
    public void Live_readout_holds_a_duplicate_coordinate_by_sample_and_clears_on_eviction()
    {
        var first = Capture(0, 0, 1);
        var second = Capture(1, 0, 2);
        second.Timestamp = first.Timestamp.AddTicks(1);
        var live = new LivePresentationViewModel { SelectedTimeWindow = ChartTimeWindow.All };
        _ = live.ApplyCaptureSamples([MeasurementSampleEvent.FromStored(first), MeasurementSampleEvent.FromStored(second)], null);
        live.PlaceCursorAt(1);
        Assert.Equal("2 V", live.ChartValueText);
        Assert.EndsWith("0000001Z", live.ChartTimestampText, StringComparison.Ordinal);

        var remaining = Enumerable.Range(2, LiveSeriesBuffer.Capacity - 1)
            .Select(index => MeasurementSampleEvent.FromStored(Capture(index, index, index))).ToArray();
        _ = live.ApplyCaptureSamples(remaining, null);
        Assert.True(live.HasCursor);
        Assert.Equal(0, live.CursorIndex);
        Assert.Equal("2 V", live.ChartValueText);
        _ = live.ApplyCaptureSamples([MeasurementSampleEvent.FromStored(Capture(LiveSeriesBuffer.Capacity + 1, 3000, 3))], null);
        Assert.False(live.HasCursor);
        Assert.True(live.FollowLive);
        Assert.Equal(LiveSeriesBuffer.Capacity, live.PlotYsLength);
        Assert.Contains("2,048", live.ChartBufferText, StringComparison.Ordinal);
    }

    private static StoredSample Capture(int? index, double? elapsed, double value) => new()
    {
        StepPath = "Suite/Acquire",
        Channel = "Response",
        Unit = "V",
        DisplayRole = "timeseries",
        SampleIndex = index,
        ElapsedMs = elapsed,
        Value = value,
        LimitLow = 0,
        LimitHigh = 2,
        Timestamp = DateTimeOffset.UnixEpoch,
    };

    [Fact]
    public void Typed_scalar_tiles_display_exact_count_and_boolean_in_run_and_results()
    {
        var count = new StoredSample { Channel = "Total", DisplayRole = "scalar", Unit = "count", Value = uint.MaxValue, InstrumentCount = uint.MaxValue };
        var route = new StoredSample { Channel = "Route", DisplayRole = "scalar", Value = 1, InstrumentBoolean = true };
        var live = new List<PresentationTileViewModel>();
        _ = PresentationRoleMap.UpsertRunGauge(live, MeasurementSampleEvent.FromStored(count), "Fixture");
        _ = PresentationRoleMap.UpsertRunGauge(live, MeasurementSampleEvent.FromStored(route), "Fixture");
        var results = PresentationRoleMap.BuildFromStoredSamples([count, route]);

        Assert.Equal("4294967295 count", live.Single(tile => tile.MetricKey == "Total").ValueText);
        Assert.Equal("True", live.Single(tile => tile.MetricKey == "Route").ValueText);
        Assert.Equal(live.Select(tile => tile.ValueText).Order(), results.Select(tile => tile.ValueText).Order());
        var limited = LimitReadout.Create(route.Value, 1, 1, route.Unit, live.Single(tile => tile.MetricKey == "Route").InstrumentValueText);
        Assert.Equal("True", limited?.Value);
        Assert.Equal("At both limits", limited?.Distance);
    }

    [Fact]
    public void Interval_trace_preserves_all_raw_rows_and_keeps_the_latest_measurement()
    {
        var samples = Enumerable.Range(0, 1250).Select(index => new StoredSample
        {
            StepPath = "Suite/Acquire",
            Channel = "Envelope",
            Unit = "V",
            Value = -index,
            DisplayRole = "timeseries",
            IsCapture = true,
            CaptureId = "envelope",
            CaptureCoordinateBasis = "InstrumentComponents MinMaxEnvelope",
            CaptureCoordinateUnit = "s",
            SampleIndex = index,
            CaptureCoordinate = index,
            CaptureIntervalStart = index,
            CaptureCoordinateEnd = index + 1,
            CaptureMaximum = index,
            Timestamp = DateTimeOffset.UnixEpoch,
            TimestampIsHostReceipt = true
        }).ToArray();
        var live = new LivePresentationViewModel();
        _ = live.ApplyCaptureSamples(samples.Select(MeasurementSampleEvent.FromStored).ToArray(), null);
        var saved = Assert.Single(PresentationRoleMap.BuildFromStoredSamples(samples));

        Assert.Empty(live.ChartBufferText);
        Assert.Equal("-1249 V", live.ChartValueText);
        Assert.Equal(7500, live.PlotYsLength);
        Assert.Equal(saved.Xs, live.PlotXs[..live.PlotYsLength]);
        Assert.Equal(saved.Ys, live.PlotYs[..live.PlotYsLength]);
        live.PlaceCursorAt(7496);
        Assert.Equal(1250, live.CursorX);
        Assert.Equal("1249 V", live.ChartValueText);
        Assert.StartsWith("Received ", live.ChartTimestampText, StringComparison.Ordinal);
    }

    [Fact]
    public void Live_and_saved_spectrum_use_nominal_markers_for_older_typed_peak_rows()
    {
        var samples = new[] { 950.0, 1050.0 }.Select(hz => new StoredSample
        {
            StepPath = "Suite/Sweep",
            Channel = "Peaks",
            Unit = "dBV",
            Value = -12,
            DisplayRole = "timeseries",
            IsCapture = true,
            CaptureId = "sweep",
            CaptureCoordinateBasis = "InstrumentComponents PeakBins",
            CaptureCoordinateUnit = "Hz",
            CaptureCoordinate = hz,
            CaptureIntervalStart = hz,
            CaptureCoordinateEnd = hz + 100,
        }).ToArray();
        var live = new LivePresentationViewModel();
        _ = live.ApplyCaptureSamples(samples.Select(MeasurementSampleEvent.FromStored).ToArray(), null);
        var saved = Assert.Single(PresentationRoleMap.BuildFromStoredSamples(samples));

        Assert.Equal("Frequency", saved.Axis.NumericLabel);
        Assert.Equal(new[] { 950.0, 950.0, 1050.0, 1050.0 }, saved.Xs);
        Assert.Equal(new[] { -12, double.NaN, -12, double.NaN }, saved.Ys);
        Assert.Equal(saved.Xs, live.PlotXs[..live.PlotYsLength]);
        Assert.Equal(saved.Ys, live.PlotYs[..live.PlotYsLength]);
    }

    [Fact]
    public void Live_and_saved_capture_aliases_share_one_trace_but_conflicting_support_is_excluded()
    {
        var execution = Guid.NewGuid();
        var samples = new[] { 100.0, 200.0 }.Select(hz => new StoredSample
        {
            StepPath = "Suite/Sweep",
            Channel = "Spectrum",
            Unit = "dBV",
            Value = -12,
            IsCapture = true,
            CaptureId = "sweep",
            StepRunId = execution,
            CaptureCoordinateUnit = "Hz",
            CaptureCoordinate = hz,
            CaptureCoordinateBasis = "PointSamples",
        }).ToArray();
        samples[1].CaptureCoordinateBasis = "InstrumentComponents PointSamples";
        var live = new LivePresentationViewModel();
        _ = live.ApplyCaptureSamples(samples.Select(MeasurementSampleEvent.FromStored).ToArray(), null);
        Assert.Equal(2, live.PlotYsLength);
        Assert.Equal(new[] { 100.0, 200.0 }, Assert.Single(PresentationRoleMap.BuildFromStoredSamples(samples)).Xs);
        var reversed = new LivePresentationViewModel();
        _ = reversed.ApplyCaptureSamples(samples.Reverse().Select(MeasurementSampleEvent.FromStored).ToArray(), null);
        Assert.Equal(0, reversed.PlotYsLength);
        Assert.Empty(PresentationRoleMap.BuildFromStoredSamples(samples.Reverse()));
        samples[1].CaptureCoordinateBasis = "PeakBins";
        _ = live.ApplyCaptureSamples([MeasurementSampleEvent.FromStored(samples[1])], null);
        Assert.Equal(0, live.PlotYsLength);
        Assert.Empty(PresentationRoleMap.BuildFromStoredSamples(samples));
        foreach (var sample in samples)
        {
            sample.CaptureId = null;
            sample.CaptureCoordinateBasis = "PointSamples";
        }
        var inferred = new LivePresentationViewModel();
        _ = inferred.ApplyCaptureSamples(samples.Reverse().Select(MeasurementSampleEvent.FromStored).ToArray(), null);
        Assert.Equal(0, inferred.PlotYsLength);
        Assert.Empty(PresentationRoleMap.BuildFromStoredSamples(samples.Reverse()));
    }

    [Theory]
    [InlineData("MinMaxEnvelope")]
    [InlineData("Legacy calibrated envelope")]
    public void Live_and_saved_render_interval_only_geometry_on_its_declared_axis(string basis)
    {
        var row = new StoredSample
        {
            Channel = "Envelope",
            DisplayRole = "timeseries",
            IsCapture = true,
            CaptureCoordinateBasis = basis,
            CaptureCoordinateUnit = "s",
            CaptureIntervalStart = 0.1,
            CaptureCoordinateEnd = 0.2,
            CaptureMaximum = 2,
            SampleIndex = 0,
            Value = 1,
        };
        var live = new LivePresentationViewModel();
        _ = live.ApplyCaptureSamples([MeasurementSampleEvent.FromStored(row)], null);
        var saved = Assert.Single(PresentationRoleMap.BuildFromStoredSamples([row]));
        Assert.Equal(PlotAxisKind.Numeric, saved.Axis.Kind);
        Assert.Equal("s", saved.Axis.Unit);
        Assert.Equal(0.1, saved.Xs[0]);
        Assert.Equal(0.2, saved.Xs[1]);
        Assert.Contains(2, saved.Ys);
        Assert.Equal(saved.Xs, live.PlotXs[..live.PlotYsLength]);
        Assert.Equal(saved.Ys, live.PlotYs[..live.PlotYsLength]);
    }

    [Fact]
    public void Time_window_snapshot_excludes_older_samples()
    {
        var key = new LiveSeriesKey("Suite/Acquire", "VDC");
        var buffer = new LiveSeriesBuffer(key);
        var t0 = DateTimeOffset.UtcNow;
        buffer.Append(1.0, t0, 0, 2, "V");
        buffer.Append(1.5, t0.AddSeconds(40), 0, 2, "V");

        var all = buffer.Snapshot(null);
        Assert.Equal(2, all.Length);
        var window = buffer.Snapshot(TimeSpan.FromSeconds(30));
        Assert.Equal(1, window.Length);
        Assert.Equal(1.5, window.Ys[0]);
    }

    [Fact]
    public void Timeseries_out_of_band_sets_attention()
    {
        var live = new LivePresentationViewModel();
        var step = Leaf();
        _ = live.ApplySample(Timeseries("VDC", 9.9, low: 0, high: 1), step.Path, null, step);
        Assert.True(live.HasChartData);
        Assert.True(live.HasChartAttention);
        Assert.Contains("Out of band", live.ChartBandText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Tile_IsOutOfBand_respects_limits()
    {
        var tile = new PresentationTileViewModel("m", PresentationTileKind.Passband, "passband", "V", "p");
        tile.Apply(1.5, 1.0, 2.0);
        Assert.False(tile.IsOutOfBand);
        tile.Apply(0.5, 1.0, 2.0);
        Assert.True(tile.IsOutOfBand);
        tile.Apply(2.5, 1.0, 2.0);
        Assert.True(tile.IsOutOfBand);
    }
}
