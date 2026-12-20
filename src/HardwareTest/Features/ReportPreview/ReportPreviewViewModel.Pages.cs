using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.ReportPreview;

public partial class ReportPreviewViewModel
{
    private int _failedPage;
    [Reactive] private string _pageInput = string.Empty;
    [Reactive] private string _pageMessage = string.Empty;

    // Only a successfully displayed image changes the page indicator.
    public int CurrentPage => _displayedPage?.Number ?? 0;
    public int PageCount => _displayedPage?.Count ?? 0;
    public string PageLocation => PageCount == 0 ? string.Empty : $"Page {CurrentPage} of {PageCount}";
    public bool HasPages => PageCount > 0;
    public bool HasMultiplePages => PageCount > 1;
    public bool HasPreviousPage => CurrentPage > 1;
    public bool HasNextPage => CurrentPage < PageCount;
    public bool CanRetryPage => _failedPage > 0;

    public ReactiveCommand<RxVoid, RxVoid> PreviousPageCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> NextPageCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> GoToPageCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> RetryPageCommand { get; }

    private void ResetPageRequest()
    {
        _failedPage = 0;
        PageMessage = string.Empty;
        PageInput = CurrentPage > 0 ? CurrentPage.ToString() : string.Empty;
        this.RaisePropertyChanged(nameof(CanRetryPage));
    }

    private void NotifyPageChanged()
    {
        ResetPageRequest();
        this.RaisePropertyChanged(nameof(CurrentPage));
        this.RaisePropertyChanged(nameof(PageCount));
        this.RaisePropertyChanged(nameof(PageLocation));
        this.RaisePropertyChanged(nameof(HasPages));
        this.RaisePropertyChanged(nameof(HasMultiplePages));
        this.RaisePropertyChanged(nameof(HasPreviousPage));
        this.RaisePropertyChanged(nameof(HasNextPage));
        this.RaisePropertyChanged(nameof(ShowEmptyState));
    }

    private async Task NavigateToPageAsync(int number)
    {
        PreviewState? preview = null;
        var expectedCount = 0;
        LoadedSelection? selection = null;
        await RunOnUiAsync(() =>
        {
            lock (_selectionLock)
            {
                if (_previewDisposed || _selectionLoading || IsBusy || _activePreview is null) return;
                ResetPageRequest();
                if (number < 1 || number > PageCount)
                {
                    PageMessage = $"Enter a page from 1 to {PageCount}.";
                    return;
                }
                if (number == CurrentPage) return;
                preview = _activePreview;
                expectedCount = PageCount;
                selection = new LoadedSelection(_selectionVersion, _selectionCancellation.Token);
                IsBusy = true;
                PageMessage = $"Loading page {number}…";
            }
        }).ConfigureAwait(false);
        if (preview is null || selection is null) return;

        string? failure = null;
        try
        {
            _ = await RenderPageAsync(preview, number, selection, expectedCount).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (selection.Token.IsCancellationRequested) { }
        catch (Exception ex) { failure = ex.Message; }
        finally
        {
            await RunOnUiAsync(() =>
            {
                lock (_selectionLock)
                {
                    if (!IsCurrentSelection(selection)) return;
                    IsBusy = _actionInProgress;
                    if (failure is null) return;
                    _failedPage = number;
                    PageMessage = $"Page {number} failed to load. Still showing page {CurrentPage}. {failure}";
                    this.RaisePropertyChanged(nameof(CanRetryPage));
                }
            }).ConfigureAwait(false);
        }
    }
}
