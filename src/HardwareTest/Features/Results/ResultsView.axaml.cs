using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Core.IO;
using HardwareTest.Core.Runs;
using HardwareTest.Features.RunTest;
using HardwareTest.Reporting;

namespace HardwareTest.Features.Results;

public partial class ResultsView : UserControl
{
    private async void OnSaveReferenceClick(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not ResultsViewModel vm || TopLevel.GetTopLevel(this) is not Window owner) return;
        vm.ReferencePromotion.RefreshPermissions();
        await BenchReferenceDialog.ShowAsync(owner, "Save golden reference", new BenchReferencePromotionView { DataContext = vm.ReferencePromotion });
        _ = ((sender as Control)?.Focus());
    }
    private ResultsViewModel? _observed;
    private bool _arranging;
    private bool _showingDetail;
    private Task _openRunTask = Task.CompletedTask;
    private string? _closedRunId;
    private Control? _signingReturnFocus;

    public ResultsView()
    {
        InitializeComponent();
        WaveformChart.SaveFigureAsync = SaveWaveformFigureAsync;
        // ListBoxItem handles Enter itself. Intercept in the tunnel so the row
        // that naturally regains focus after Close can reopen its saved run.
        RunResultsList.AddHandler(KeyDownEvent, OnRunsKeyDown, RoutingStrategies.Tunnel);
        RunIdentityButton.Flyout!.Opened += (_, _) =>
        {
            RunIdentityBox.FontSize = FontSize;
            _ = RunIdentityBox.Focus();
        };
        RunIdentityButton.Flyout.Closed += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (RunIdentityButton.IsEffectivelyVisible && RunIdentityButton.IsEffectivelyEnabled
                && _observed?.ShowAttestationPrompt != true)
            {
                _ = RunIdentityButton.Focus();
            }
        }, DispatcherPriority.Loaded);
        DataContextChanged += (_, _) => ObserveViewModel();
        AttachedToVisualTree += (_, _) => ObserveViewModel();
        DetachedFromVisualTree += (_, _) => StopObserving();
        SizeChanged += (_, _) => ArrangeResults();
        PropertyChanged += (_, e) => { if (e.Property == FontSizeProperty) ArrangeResults(); };
    }

    private async Task<string?> SaveWaveformFigureAsync(bool logX, bool shade)
    {
        if (DataContext is not ResultsViewModel vm || TopLevel.GetTopLevel(this) is not { } owner
            || vm.CreateWaveformFigure(logX, shade) is not { } snapshot)
        {
            return null;
        }

        using var destination = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save waveform PDF",
            SuggestedFileName = $"waveform-{HardwareTest.Core.Text.ShortId.Display(snapshot.RunId)}.pdf",
            DefaultExtension = "pdf",
            FileTypeChoices = [new FilePickerFileType("PDF document") { Patterns = ["*.pdf"] }],
            ShowOverwritePrompt = true,
        });
        if (destination is null) return null;
        var path = destination.TryGetLocalPath() ?? throw new IOException("Choose a local folder to save the waveform PDF.");
        ReportDesktopActions.ValidateCopyDestination(path, snapshot.RunsDirectory);
        var pdf = await snapshot.Figure.CompilePdfAsync(snapshot.DataDirectory);
        await AtomicFile.WriteAllBytesAsync(path, pdf);
        return destination.Name;
    }

    private void OnResultSectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, ResultSections) || RunDetailsScroller is null) return;
        var index = ResultSections.SelectedIndex;
        RunDetailsScroller.IsVisible = index == 0;
        SavedWaveforms.IsVisible = index == 1;
        SavedReports.IsVisible = index == 2;
        SavedComparison.IsVisible = index == 3;
        SavedStatus.IsVisible = index == 4;
        ArrangeResults();
    }

    private void ObserveViewModel()
    {
        StopObserving();
        _observed = DataContext as ResultsViewModel;
        _showingDetail = _observed?.ShowDetail == true;
        _closedRunId = _showingDetail ? null : _observed?.SelectedRun?.RunId;
        _observed?.PropertyChanged += OnResultsChanged;
        ArrangeResults();
        if (_observed?.ShowAttestationPrompt == true) FocusSigningPrompt();
    }

    private void StopObserving()
    {
        _observed?.PropertyChanged -= OnResultsChanged;
        _observed = null;
    }

    private void OnResultsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ResultsViewModel.OpenedRun))
        {
            ResultSections.SelectedIndex = 0;
            RunDetailsScroller.Offset = default;
            SavedReports.Offset = default;
            SavedComparison.Offset = default;
            SavedStatus.Offset = default;
        }
        if (e.PropertyName is nameof(ResultsViewModel.ShowAttestationPrompt) or nameof(ResultsViewModel.ShowAttestationPin))
        {
            FocusSigningPrompt();
            return;
        }
        if (e.PropertyName != nameof(ResultsViewModel.ShowDetail)) return;
        var vm = _observed;
        var detail = vm?.ShowDetail == true;
        var wasShowing = _showingDetail;
        _showingDetail = detail;
        if (wasShowing && !detail) _closedRunId = vm?.SelectedRun?.RunId;
        ArrangeResults();
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(vm, _observed) || !IsEffectivelyVisible || vm?.ShowDetail != detail) return;
            if (detail)
            {
                _ = ResultsCloseButton.Focus();
            }
            else if (wasShowing)
            {
                Control? row = null;
                if (RunResultsList.SelectedItem is { } selected)
                {
                    RunResultsList.ScrollIntoView(selected);
                    row = RunResultsList.ContainerFromItem(selected);
                }
                if (row?.Focus() != true) _ = RunResultsList.Focus();
            }
        }, DispatcherPriority.Loaded);
    }

    private void FocusSigningPrompt()
    {
        var vm = _observed;
        if (vm?.ShowAttestationPrompt == true && ResultsLayout.IsEnabled)
        {
            _signingReturnFocus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
            ResultsLayout.IsEnabled = false;
        }
        else if (vm?.ShowAttestationPrompt != true)
        {
            ResultsLayout.IsEnabled = true;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(vm, _observed) || !IsEffectivelyVisible) return;
            if (vm?.ShowAttestationPrompt == true)
            {
                _ = vm.ShowAttestationPin ? AttestationPinBox.Focus() : AttestationCaptureButton.Focus();
            }
            else
            {
                var previous = _signingReturnFocus;
                _signingReturnFocus = null;
                _ = previous?.IsEffectivelyVisible == true && previous.IsEffectivelyEnabled
                    ? previous.Focus()
                    : ResultsExportButton.IsEffectivelyVisible ? ResultsExportButton.Focus() : ResultsCloseButton.Focus();
            }
        }, DispatcherPriority.Loaded);
    }

    private void ArrangeResults()
    {
        if (_arranging) return;
        _arranging = true;
        try
        {
            var wide = ResultSections.SelectedIndex != 1 && Bounds.Width >= (FontSize > 16 ? 1100 : 860);
            var detail = _observed?.ShowDetail == true;
            RunActions.IsVisible = !detail || ResultSections.SelectedIndex != 1;
            ResultsLayout.ColumnDefinitions[1].Width = wide && detail ? new GridLength(440) : new GridLength(0);
            Grid.SetColumn(ResultsDetailPane, wide ? 1 : 0);
            ResultsListPane.IsVisible = wide || !detail;
            var caption = wide ? "Close details" : "Back to results";
            if (!Equals(ResultsCloseButton.Content, caption)) ResultsCloseButton.Content = caption;
            ResultsNavigationHint.Text = detail && !wide
                ? "Back to results returns to the selected run."
                : "Select a run to view its details. Double-click opens its default report.";
        }
        finally { _arranging = false; }
    }

    private async void OnRunsTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Control source) return;
        var row = source.GetVisualAncestors().OfType<ListBoxItem>().FirstOrDefault();
        if (row?.DataContext is not TestRunSummary summary || _closedRunId != summary.RunId) return;
        await ReopenSelectedRunAsync();
    }

    private async void OnRunsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not ResultsViewModel { ShowDetail: false, SelectedRun: not null }) return;
        e.Handled = true;
        await ReopenSelectedRunAsync();
    }

    private void OnResultsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Escape) return;
        if (DataContext is ResultsViewModel { ShowAttestationPrompt: true } signing)
        {
            signing.CancelPendingReportAction();
            e.Handled = true;
            return;
        }
        if (DataContext is not ResultsViewModel { ShowDetail: true }) return;
        if (ResultsCloseButton.Command?.CanExecute(null) == true)
        {
            ResultsCloseButton.Command.Execute(null);
            e.Handled = true;
        }
    }

    private void OnRunIdentityKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        RunIdentityButton.Flyout?.Hide();
    }

    private async Task ReopenSelectedRunAsync()
    {
        if (DataContext is not ResultsViewModel { ShowDetail: false, IsBusy: false, SelectedRun: { } selected } vm) return;

        // The detail can be closed while its comparison and history are loading.
        await _openRunTask;
        if (!_openRunTask.IsCompleted || !ReferenceEquals(vm, _observed) || !IsEffectivelyVisible
            || vm.ShowDetail || vm.IsBusy || vm.SelectedRun?.RunId != selected.RunId)
        {
            return;
        }

        _openRunTask = OpenRunDetailsAsync(vm);
        await _openRunTask;
    }

    private async Task OpenRunDetailsAsync(ResultsViewModel vm)
    {
        try { await vm.OpenSelectedRunAsync(); }
        catch (Exception error) { if (ReferenceEquals(vm, DataContext)) vm.Status = $"Could not open run details: {error.Message}"; }
    }

    private async void OnRunsDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is ResultsViewModel vm)
        {
            try { await vm.OpenSelectedRunDefaultReportAsync(); }
            catch (Exception error) { if (ReferenceEquals(vm, DataContext)) vm.Status = $"Could not open the report: {error.Message}"; }
        }
    }
}
