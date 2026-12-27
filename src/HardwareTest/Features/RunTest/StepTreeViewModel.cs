using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using StepFilter = HardwareTest.Features.RunTest.StepStatusFilter;

namespace HardwareTest.Features.RunTest;

/// Plan tree, scope lists (stage / section / subsection), visible step rows, filters and fail navigation.
public partial class StepTreeViewModel : ReactiveObject
{
    private readonly List<HierarchyStepViewModel> _fullHierarchy = [];
    private readonly Func<IEnumerable<OpenTapStepNode>> _stepTreeSource;
    private readonly Func<string, StepAttemptSummary?> _attemptLookup;
    private readonly Action _openSelectedDetail;
    private readonly Action _refreshHero;
    private readonly Func<string> _getCurrentStepPath;

    private bool _suppressStageFilter;
    private bool _suppressSubsectionFilter;
    private bool _suppressNestedFilter;
    private bool _syncingListSelection;

    public StepTreeViewModel(
        Func<IEnumerable<OpenTapStepNode>>? stepTreeSource = null,
        Func<string, StepAttemptSummary?>? attemptLookup = null,
        Action? openSelectedDetail = null,
        Action? refreshHero = null,
        Func<string>? getCurrentStepPath = null)
    {
        _stepTreeSource = stepTreeSource ?? Array.Empty<OpenTapStepNode>;
        _attemptLookup = attemptLookup ?? (_ => null);
        _openSelectedDetail = openSelectedDetail ?? (() => { });
        _refreshHero = refreshHero ?? (() => { });
        _getCurrentStepPath = getCurrentStepPath ?? (() => string.Empty);

        NextFailCommand = ReactiveCommand.Create(() => CycleFail(forward: true));
        PrevFailCommand = ReactiveCommand.Create(() => CycleFail(forward: false));
        JumpToCurrentCommand = ReactiveCommand.Create(() => JumpToCurrent(changeScope: true));
        ClearScopeCommand = ReactiveCommand.Create(ClearScope);
        OpenScopeCommand = ReactiveCommand.Create<StepScopeLink>(link => OpenScope(link.Step));
        SelectCurrentGroupCommand = ReactiveCommand.Create(() =>
        {
            if (ActiveScopeStep is { } scope) SelectedStep = scope;
            SyncSelectedStepListItem();
        });
        FilterFailCommand = ReactiveCommand.Create(FilterFail);
        ClearStatusFilterCommand = ReactiveCommand.Create(() =>
        {
            StepStatusFilter = StepFilter.All;
        });
        ToggleCompactCommand = ReactiveCommand.Create(() => { CompactStepRows = !CompactStepRows; });
        FocusStepSearchCommand = ReactiveCommand.Create(
            () => RequestFocusStepSearch?.Invoke(this, EventArgs.Empty));
        SetStepFilterCommand = ReactiveCommand.Create<string>(filter =>
        {
            if (!string.IsNullOrWhiteSpace(filter))
            {
                StepStatusFilter = filter;
            }
        });
        SetSuiteFilterCommand = ReactiveCommand.Create<string>(filter =>
        {
            if (!string.IsNullOrWhiteSpace(filter))
            {
                SetSuiteStatusFilter(filter, toggleOff: true);
            }
        });

        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SelectedStep)) RaiseCurrentGroupSelection();

            if (args.PropertyName == nameof(SelectedStage) && !_suppressStageFilter)
            {
                _drilledScope = null;
                _suppressSubsectionFilter = true;
                try
                {
                    SelectedSubsection = null;
                }
                finally
                {
                    _suppressSubsectionFilter = false;
                }

                ApplyStageFilter();
            }
            else if (args.PropertyName == nameof(SelectedSubsection) && !_suppressSubsectionFilter)
            {
                _drilledScope = null;
                _suppressNestedFilter = true;
                try
                {
                    SelectedNestedSubsection = null;
                }
                finally
                {
                    _suppressNestedFilter = false;
                }

                RebuildNestedSubsections();
                RebuildVisibleStepList();
                ResolveSelectedStep();
            }
            else if (args.PropertyName == nameof(SelectedNestedSubsection) && !_suppressNestedFilter)
            {
                _drilledScope = null;
                RebuildVisibleStepList();
                ResolveSelectedStep();
            }
            else if (args.PropertyName is nameof(StepStatusFilter) or nameof(StepSearchText))
            {
                RebuildVisibleStepList();
                if (args.PropertyName == nameof(StepStatusFilter))
                {
                    this.RaisePropertyChanged(nameof(IsFilteredToFail));
                    this.RaisePropertyChanged(nameof(IsStatusFilterActive));
                    this.RaisePropertyChanged(nameof(StatusFilterBannerText));
                    this.RaisePropertyChanged(nameof(IsFilterAll));
                    this.RaisePropertyChanged(nameof(IsFilterPass));
                    this.RaisePropertyChanged(nameof(IsFilterFail));
                    this.RaisePropertyChanged(nameof(IsFilterAttention));
                    this.RaisePropertyChanged(nameof(IsFilterError));
                    this.RaisePropertyChanged(nameof(IsFilterCancelled));
                    this.RaisePropertyChanged(nameof(IsFilterSkipped));
                    this.RaisePropertyChanged(nameof(IsFilterRunning));
                    this.RaisePropertyChanged(nameof(IsFilterPending));
                }
            }
            else if (args.PropertyName == nameof(SelectedStepListItem) && !_syncingListSelection)
            {
                AdoptSelectedStepListItem();
            }
        };
    }

    public ObservableCollection<HierarchyStepViewModel> Hierarchy { get; } = [];
    public ObservableCollection<HierarchyStepViewModel> StepRows { get; } = [];
    public ObservableCollection<StageItemViewModel> Stages { get; } = [];
    public ObservableCollection<StageItemViewModel> Subsections { get; } = [];
    public ObservableCollection<StageItemViewModel> NestedSubsections { get; } = [];

    public IReadOnlyList<StepListItemViewModel> StepListItems
    {
        get;
        private set
        {
            _ = this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(UseSimpleStepList));
        }
    } = [];

    public bool UseSimpleStepList => StepListItems.Count <= 100;

    public IReadOnlyList<HierarchyStepViewModel> FullHierarchy => _fullHierarchy;

    public event EventHandler? RequestScrollToSelectedStep;
    public event EventHandler? RequestFocusStepSearch;

    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> NextFailCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> PrevFailCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> JumpToCurrentCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> ClearScopeCommand { get; }
    public ReactiveCommand<StepScopeLink, ReactiveUI.Primitives.RxVoid> OpenScopeCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> SelectCurrentGroupCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> FilterFailCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> ClearStatusFilterCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> ToggleCompactCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> FocusStepSearchCommand { get; }
    public ReactiveCommand<string, ReactiveUI.Primitives.RxVoid> SetStepFilterCommand { get; }
    public ReactiveCommand<string, ReactiveUI.Primitives.RxVoid> SetSuiteFilterCommand { get; }

    [Reactive] private StageItemViewModel? _selectedStage;
    [Reactive] private StageItemViewModel? _selectedSubsection;
    [Reactive] private StageItemViewModel? _selectedNestedSubsection;
    [Reactive] private HierarchyStepViewModel? _selectedStep;
    [Reactive] private StepListItemViewModel? _selectedStepListItem;
    [Reactive] private string _stepStatusFilter = StepFilter.All;
    [Reactive] private string _stepSearchText = string.Empty;
    [Reactive] private bool _hasSubsections;
    [Reactive] private bool _hasNestedSubsections;
    [Reactive] private bool _compactStepRows;
    [Reactive] private string _breadcrumbText = "Entire program";
    [Reactive] private string _breadcrumbDetailText = string.Empty;
    [Reactive] private IReadOnlyList<StepScopeLink> _scopeAncestors = [];
    [Reactive] private string _currentScopeName = "Entire program";
    private HierarchyStepViewModel? _drilledScope;
    [Reactive] private int _suitePassedCount;
    [Reactive] private int _suiteFailedCount;
    [Reactive] private int _suitePendingCount;
    [Reactive] private int _suiteErrorCount;
    [Reactive] private int _suiteCancelledCount;
    [Reactive] private int _suiteSkippedCount;

    /// True when the step list is currently narrowed to failed steps only (set automatically after a suite fail).
    public bool IsFilteredToFail => string.Equals(_stepStatusFilter, StepFilter.Fail, StringComparison.Ordinal);
    public bool IsStatusFilterActive => !IsFilterAll;
    public string StatusFilterBannerText => StepStatusFilter switch
    {
        StepFilter.Fail => "Showing fails",
        StepFilter.Pass => "Showing passed",
        StepFilter.Pending => "Showing pending",
        StepFilter.Running => "Showing running",
        StepFilter.Attention => "Showing steps needing attention",
        StepFilter.Error => "Showing errors",
        StepFilter.Cancelled => "Showing cancelled steps",
        StepFilter.Skipped => "Showing skipped steps",
        _ => string.Empty,
    };
    public bool IsFilterAll => string.Equals(_stepStatusFilter, StepFilter.All, StringComparison.Ordinal);
    public bool IsFilterPass => string.Equals(_stepStatusFilter, StepFilter.Pass, StringComparison.Ordinal);
    public bool IsFilterFail => string.Equals(_stepStatusFilter, StepFilter.Fail, StringComparison.Ordinal);
    public bool IsFilterAttention => _stepStatusFilter == StepFilter.Attention;
    public bool IsFilterError => _stepStatusFilter == StepFilter.Error;
    public bool IsFilterCancelled => _stepStatusFilter == StepFilter.Cancelled;
    public bool IsFilterSkipped => _stepStatusFilter == StepFilter.Skipped;
    public bool IsFilterRunning => string.Equals(_stepStatusFilter, StepFilter.Running, StringComparison.Ordinal);
    public bool IsFilterPending => string.Equals(_stepStatusFilter, StepFilter.Pending, StringComparison.Ordinal);
    public bool HasFailedLeaves => SuiteFailedCount > 0;

    public HierarchyStepViewModel? ActiveScopeStep
        => _drilledScope ?? SelectedNestedSubsection?.Step ?? SelectedSubsection?.Step ?? SelectedStage?.Step;

    public bool ShowGroupSelector => ActiveScopeStep is not null && !StepListItems.Any(row => row.IsCurrentScope);
    public bool CurrentGroupSelected => SelectedStep is not null && ReferenceEquals(SelectedStep, ActiveScopeStep);
    public string CurrentGroupSelectionLabel => CurrentGroupSelected ? "Group selected" : "Select group";

    private void RaiseCurrentGroupSelection()
    {
        this.RaisePropertyChanged(nameof(CurrentGroupSelected));
        this.RaisePropertyChanged(nameof(CurrentGroupSelectionLabel));
    }

    /// Mirrors the host plan tree into fresh view models, then restores stage / step selection by path.
    public void RebuildFromHost(string? preserveStagePath = null, string? preserveStepPath = null)
    {
        _referenceAcceptanceStage = null;
        _referenceAcceptanceParent = null;
        _programOutcome = null;
        _programUnmeasured = false;
        _underWay = false;
        _fullHierarchy.Clear();
        Hierarchy.Clear();
        Stages.Clear();
        Subsections.Clear();
        NestedSubsections.Clear();
        StepRows.Clear();
        StepListItems = [];
        foreach (var node in _stepTreeSource())
        {
            _fullHierarchy.Add(new HierarchyStepViewModel(node));
        }

        foreach (var root in _fullHierarchy)
        {
            Hierarchy.Add(root);
        }

        Stages.Add(new StageItemViewModel(null, "Entire program"));
        foreach (var root in _fullHierarchy)
        {
            foreach (var stage in EnumerateStages(root))
            {
                Stages.Add(new StageItemViewModel(stage, stage.Name));
            }
        }

        RollupParentStatuses();
        RestoreSelection(preserveStagePath, preserveStepPath);
        this.RaisePropertyChanged(nameof(HasHierarchyOverview));
    }

    /// True when the plan has at least one named stage besides Entire program.
    public bool HasHierarchyOverview => Stages.Count > 1;

    public void RestoreSelection(string? preserveStagePath, string? preserveStepPath)
    {
        if (_drilledScope is { } scope) _drilledScope = FindByPath(scope.Path);
        _suppressStageFilter = true;
        try
        {
            if (!string.IsNullOrWhiteSpace(preserveStagePath))
            {
                SelectedStage = Stages.FirstOrDefault(s =>
                    string.Equals(s.Path, preserveStagePath, StringComparison.OrdinalIgnoreCase))
                    ?? Stages.FirstOrDefault();
            }
            else if (SelectedStage is null || !Stages.Contains(SelectedStage))
            {
                SelectedStage = Stages.FirstOrDefault();
            }
        }
        finally
        {
            _suppressStageFilter = false;
        }

        ApplyStageFilter(preserveStepPath);
    }

    public void ClearNestedSubsection() => SelectedNestedSubsection = null;

    /// Resets stage and section filters so the step list shows the entire program.
    public void ClearScope()
    {
        _drilledScope = null;
        if (Stages.Count == 0)
        {
            SelectedNestedSubsection = null;
            SelectedSubsection = null;
            return;
        }

        _suppressNestedFilter = true;
        _suppressSubsectionFilter = true;
        try
        {
            SelectedNestedSubsection = null;
            SelectedSubsection = null;
        }
        finally
        {
            _suppressNestedFilter = false;
            _suppressSubsectionFilter = false;
        }

        var entire = Stages.FirstOrDefault(s => s.Step is null);
        if (entire is null)
        {
            RebuildVisibleStepList();
            ResolveSelectedStep();
            RefreshBreadcrumb();
            return;
        }

        if (!ReferenceEquals(SelectedStage, entire))
        {
            SelectedStage = entire;
            return;
        }

        RebuildVisibleStepList();
        ResolveSelectedStep();
        RefreshBreadcrumb();
    }

    public bool IsWholePlanSelection(string path)
        => _fullHierarchy.Any(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));

    /// True when the current selection is on screen as a list row or the active stage/section chip.
    public bool IsSelectedStepVisible()
    {
        if (SelectedStep is null)
        {
            return false;
        }

        if (StepRows.Any(r => ReferenceEquals(r, SelectedStep)))
        {
            return true;
        }

        if (StepListItems.Any(i => ReferenceEquals(i.Step, SelectedStep)))
        {
            return true;
        }

        return CurrentGroupSelected
            || ReferenceEquals(SelectedStage?.Step, SelectedStep)
            || ReferenceEquals(SelectedSubsection?.Step, SelectedStep)
            || ReferenceEquals(SelectedNestedSubsection?.Step, SelectedStep);
    }

    public HierarchyStepViewModel? FindByPath(string? path)
        => string.IsNullOrWhiteSpace(path)
            ? null
            : StepHierarchy.Flatten(_fullHierarchy)
                .FirstOrDefault(s => string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase));

    /// Selects the leaf a foreign page (Inspect) asked to reveal, widening filters if it is hidden.
    public void ApplySelectionFromInspect(string? stepPath)
    {
        if (string.IsNullOrWhiteSpace(stepPath))
        {
            return;
        }

        var leaf = StepHierarchy.Flatten(_fullHierarchy)
            .FirstOrDefault(s => s.Children.Count == 0
                && string.Equals(s.Path, stepPath, StringComparison.OrdinalIgnoreCase));
        if (leaf is null)
        {
            return;
        }

        SelectScopeForStep(leaf);
        RevealInVisibleList(leaf);

        SelectedStep = leaf;
        SyncSelectedStepListItem();
        RebuildVisibleStepList();
        RaiseRequestScroll();
    }

    /// Reveals the current step. When <paramref name="changeScope"/> is false, only selects/scrolls
    /// if that step is already in the visible list — avoids ejecting the operator from another stage.
    public void JumpToCurrent(bool changeScope = true)
    {
        var currentPath = _getCurrentStepPath();
        if (string.IsNullOrWhiteSpace(currentPath))
        {
            return;
        }

        var match = StepHierarchy.Flatten(_fullHierarchy)
            .FirstOrDefault(s => string.Equals(s.Path, currentPath, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return;
        }

        if (changeScope)
        {
            SelectScopeForStep(match);
            RevealInVisibleList(match);
        }
        else if (!StepListItems.Any(i =>
                     ReferenceEquals(i.Step, match)
                     || string.Equals(i.Path, match.Path, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        SelectedStep = match;
        SyncSelectedStepListItem();
        RaiseRequestScroll();
    }

    public void RaiseRequestScroll() => RequestScrollToSelectedStep?.Invoke(this, EventArgs.Empty);

    /// Selects the first failed leaf in the plan and scrolls it into view after a failing verdict.
    public void MaybeAutoFocusFail()
    {
        var firstFail = HierarchyRollup.EnumerateLeaves(_fullHierarchy)
            .FirstOrDefault(l => StatusChip.FromStatus(l.StatusText, l.Verdict) == "Fail");
        if (firstFail is null)
        {
            return;
        }

        SelectScopeForStep(firstFail);
        RevealInVisibleList(firstFail);
        SelectedStep = firstFail;
        SyncSelectedStepListItem();
        RaiseRequestScroll();
    }

    private void CycleFail(bool forward)
    {
        var fails = HierarchyRollup.EnumerateLeaves(_fullHierarchy)
            .Where(l => StatusChip.FromStatus(l.StatusText, l.Verdict) == "Fail")
            .ToList();
        if (fails.Count == 0)
        {
            return;
        }

        var currentIndex = SelectedStep is null ? -1 : fails.FindIndex(f => ReferenceEquals(f, SelectedStep));
        var nextIndex = currentIndex < 0
            ? forward ? 0 : fails.Count - 1
            : forward
                ? (currentIndex + 1) % fails.Count
                : (currentIndex - 1 + fails.Count) % fails.Count;
        SelectScopeForStep(fails[nextIndex]);
        RevealInVisibleList(fails[nextIndex]);
        SelectedStep = fails[nextIndex];
        SyncSelectedStepListItem();
        RaiseRequestScroll();
        _openSelectedDetail();
    }

    private void FilterFail() => SetSuiteStatusFilter(StepFilter.Fail, toggleOff: false);

    /// Suite chips are program-wide counts; select Entire program before applying the status filter.
    /// Clicking the already-selected chip on Entire program clears back to All.
    private void SetSuiteStatusFilter(string filter, bool toggleOff)
    {
        var entire = Stages.FirstOrDefault(s => s.Step is null);
        var alreadyEntire = ActiveScopeStep is null;
        var alreadyThisFilter = string.Equals(StepStatusFilter, filter, StringComparison.Ordinal);
        if (entire is not null) ClearScope();

        StepStatusFilter = toggleOff && alreadyEntire && alreadyThisFilter
            ? StepFilter.All
            : filter;
    }

    public void OpenScope(HierarchyStepViewModel? group)
    {
        if (group is null)
        {
            ClearScope();
            RaiseRequestScroll();
            return;
        }

        if (group.Children.Count == 0 || !StepHierarchy.Flatten(_fullHierarchy).Contains(group)) return;
        var previous = SelectedStep;
        SyncOverviewSelection(group);
        _drilledScope = group;
        RebuildVisibleStepList();
        ResolveSelectedStep(previous is not null && StepHierarchy.IsWithin(group, previous) ? previous.Path : group.Path);
        RaiseRequestScroll();
    }

    private void SelectScopeForStep(HierarchyStepViewModel leaf)
    {
        var closestGroup = StepHierarchy.Flatten(_fullHierarchy).LastOrDefault(step => step.Children.Contains(leaf));
        if (closestGroup is not null) OpenScope(closestGroup);
        else SyncOverviewSelection(leaf);
    }

    private void SyncOverviewSelection(HierarchyStepViewModel step)
    {
        var containingStage = Stages.FirstOrDefault(s => s.Step is not null && StepHierarchy.IsWithin(s.Step, step))
            ?? Stages.FirstOrDefault(s => s.Step is null);
        if (containingStage is not null && !ReferenceEquals(SelectedStage, containingStage))
        {
            SelectedStage = containingStage;
        }

        var containingSubsection = Subsections.FirstOrDefault(s =>
            s.Step is not null && StepHierarchy.IsWithin(s.Step, step));
        if (!ReferenceEquals(SelectedSubsection, containingSubsection))
        {
            SelectedSubsection = containingSubsection;
        }

        var containingNested = NestedSubsections.FirstOrDefault(s =>
            s.Step is not null && StepHierarchy.IsWithin(s.Step, step));
        if (!ReferenceEquals(SelectedNestedSubsection, containingNested))
        {
            SelectedNestedSubsection = containingNested;
        }
    }

    /// Clears search then status filter so <paramref name="step"/> appears in the visible rows.
    private void RevealInVisibleList(HierarchyStepViewModel step)
    {
        if (StepRows.Any(r => ReferenceEquals(r, step)))
        {
            return;
        }

        if (!string.IsNullOrEmpty(StepSearchText))
        {
            StepSearchText = string.Empty;
        }

        if (!StepRows.Any(r => ReferenceEquals(r, step))
            && !string.Equals(StepStatusFilter, StepFilter.All, StringComparison.Ordinal))
        {
            StepStatusFilter = StepFilter.All;
        }
    }

    private static IEnumerable<HierarchyStepViewModel> EnumerateStages(HierarchyStepViewModel root)
    {
        if (!root.IsStage && root.Children.Count == 0)
        {
            yield break;
        }

        if (root.Children.Count > 0 && root.Children.Any(c => c.IsStage || c.Children.Count > 0))
        {
            foreach (var child in root.Children.Where(c => c.IsStage || c.Children.Count > 0))
            {
                yield return child;
            }

            yield break;
        }

        yield return root;
    }
}
