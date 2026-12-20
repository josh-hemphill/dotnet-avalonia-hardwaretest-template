using ReactiveUI;

namespace HardwareTest.Features.Results;

/// One-based navigation over a run-local set. Empty sets have no current page.
public sealed class ResultsPager(string subject, int pageSize, Action<ResultsPager> showPage) : ReactiveObject
{
    public string Subject { get; } = subject;
    public int PageSize { get; } = pageSize;
    public int Total { get; private set; }
    public int Page { get; private set; }
    public int PageCount => Total == 0 ? 0 : ((Total - 1) / PageSize) + 1;
    public int Offset => Page == 0 ? 0 : (Page - 1) * PageSize;
    public bool HasPrevious => Page > 1;
    public bool HasNext => Page < PageCount;
    public bool CanPage => PageCount > 1;

    internal string Describe(string singular, string plural)
    {
        if (!CanPage) return Total == 1 ? $"1 {singular}." : $"{Total} {plural}.";
        var last = Offset + Math.Min(PageSize, Total - Offset);
        var range = last == Offset + 1 ? $"{last}" : $"{Offset + 1}–{last}";
        return $"Page {Page} of {PageCount} · {range} of {Total} {plural}.";
    }

    internal void Reset(int total)
    {
        Total = total;
        Display(total == 0 ? 0 : 1);
    }

    public void GoToPage(int requested)
    {
        if (Total == 0) return;
        var page = Math.Clamp(requested, 1, PageCount);
        if (page != Page) Display(page);
    }

    private void Display(int page)
    {
        Page = page;
        showPage(this);
        this.RaisePropertyChanged(nameof(CanPage));
        this.RaisePropertyChanged(nameof(HasPrevious));
        this.RaisePropertyChanged(nameof(HasNext));
    }
}
