using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using HardwareTest.Features.Presentation;
using HardwareTest.Widgets.MeasurementPlot;

namespace HardwareTest.Features.RunTest;

public partial class RunChartWorkspaceView : UserControl
{
    private readonly CompositeDisposable _subscriptions = [];
    private RunTestViewModel? _subscribed;

    public RunChartWorkspaceView()
    {
        InitializeComponent();
        if (ChartOptionsButton.Flyout is Flyout { Content: ScrollViewer options } flyout)
            flyout.Opened += (_, _) => options.FontSize = FontSize;
        DataContextChanged += OnDataContextChanged;
        DetachedFromVisualTree += (_, _) => Unsubscribe();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        Unsubscribe();
        if (DataContext is not RunTestViewModel vm)
        {
            return;
        }

        _subscribed = vm;
        vm.Live.PlotDataChanged += OnPlotDataChanged;
        vm.Live.PropertyChanged += OnLivePropertyChanged;
        vm.Live.Events.CollectionChanged += OnEventsChanged;
        vm.Workspace.PropertyChanged += OnWorkspacePropertyChanged;
        Plot.CursorChanged += OnPlotCursorChanged;
        _subscriptions.Add(vm.Live.ResetViewCommand.Subscribe(_ => ApplyPlot(vm, force: true)));
        ApplyPlot(vm, force: true);
    }

    private void Unsubscribe()
    {
        _subscriptions.Clear();
        if (_subscribed is null)
        {
            return;
        }

        _subscribed.Live.PlotDataChanged -= OnPlotDataChanged;
        _subscribed.Live.PropertyChanged -= OnLivePropertyChanged;
        _subscribed.Live.Events.CollectionChanged -= OnEventsChanged;
        _subscribed.Workspace.PropertyChanged -= OnWorkspacePropertyChanged;
        Plot.CursorChanged -= OnPlotCursorChanged;
        _subscribed = null;
    }

    private void OnPlotDataChanged(object? sender, EventArgs e)
    {
        if (_subscribed is null)
        {
            return;
        }

        ApplyPlot(_subscribed, force: false);
    }

    private void OnEventsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_subscribed is null)
        {
            return;
        }

        ApplyMarks(_subscribed);
    }

    private void OnWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RunWorkspaceViewModel.ShowChart) && _subscribed is { Workspace.ShowChart: true } vm)
        {
            ApplyPlot(vm, force: true);
        }
    }

    private void OnLivePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_subscribed is null)
        {
            return;
        }

        if (e.PropertyName == nameof(LivePresentationViewModel.FollowLive))
        {
            ApplyFollowLive(_subscribed);
            return;
        }

        if (e.PropertyName == nameof(LivePresentationViewModel.PlotOutOfBandSpans))
        {
            ApplyMarks(_subscribed);
            return;
        }

        if (e.PropertyName == nameof(LivePresentationViewModel.HasCursor) && !_subscribed.Live.HasCursor)
        {
            Plot.SetCursor(null, announce: false);
        }
    }

    private void OnPlotCursorChanged(object? sender, PlotCursorChangedEventArgs e)
    {
        if (_subscribed is null)
        {
            return;
        }

        if (e.SampleIndex is not { } index)
        {
            _subscribed.Live.ClearCursor();
            return;
        }

        _subscribed.Live.PlaceCursorAt(index);
    }

    private void ApplyFollowLive(RunTestViewModel vm)
    {
        void Push()
        {
            Plot.SetFollowLive(vm.Live.FollowLive);
            if (vm.Live.FollowLive)
            {
                Plot.ResetView();
            }
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ApplyFollowLive(vm));
            return;
        }

        Push();
    }

    private void ApplyMarks(RunTestViewModel vm)
    {
        void Push()
        {
            Plot.SetEvents(vm.Live.SelectedSeries?.Key.IsCapture == true ? [] : SeriesTimingChrome.ToPlotTicks(vm.Live.Events));
            Plot.SetOutOfBandSpans(vm.Live.PlotOutOfBandSpans);
            Plot.RefreshOverlays();
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ApplyMarks(vm));
            return;
        }

        Push();
    }

    private void ApplyPlot(RunTestViewModel vm, bool force)
    {
        var live = vm.Live;
        void Push()
        {
            Plot.SetLabels(string.Empty, live.PlotYLabel, live.PlotLegendText);
            Plot.SetLimits(live.PlotPointLimits is null ? live.PlotLimitLow : null,
                live.PlotPointLimits is null ? live.PlotLimitHigh : null);
            Plot.SetPointLimits(live.PlotPointLimits);
            Plot.SetLayers(live.Overlay.ReadLayers());
            Plot.SetEvents(live.SelectedSeries?.Key.IsCapture == true ? [] : SeriesTimingChrome.ToPlotTicks(live.Events));
            Plot.SetOutOfBandSpans(live.PlotOutOfBandSpans);
            Plot.SetFollowLive(live.FollowLive);
            Plot.UpdateSeries(live.PlotXs, live.PlotYs, live.PlotYsLength, live.PlotAxis, live.FollowLive, force,
                liveCursorIndex: live.CursorIndex, useLiveCursor: true);
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ApplyPlot(vm, force));
            return;
        }

        Push();
    }
}
