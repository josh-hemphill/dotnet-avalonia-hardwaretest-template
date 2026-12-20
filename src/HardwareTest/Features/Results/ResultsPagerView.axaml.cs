using Avalonia.Controls;
using Avalonia.Interactivity;

namespace HardwareTest.Features.Results;

public partial class ResultsPagerView : UserControl
{
    public ResultsPagerView() => InitializeComponent();

    private void OnFirst(object? sender, RoutedEventArgs e) => Navigate(FirstPage, _ => 1);
    private void OnPrevious(object? sender, RoutedEventArgs e) => Navigate(PreviousPage, pager => pager.Page - 1);
    private void OnNext(object? sender, RoutedEventArgs e) => Navigate(NextPage, pager => pager.Page + 1);
    private void OnLast(object? sender, RoutedEventArgs e) => Navigate(LastPage, pager => pager.PageCount);

    private void Navigate(Button button, Func<ResultsPager, int> destination)
    {
        if (DataContext is not ResultsPager pager) return;
        pager.GoToPage(destination(pager));
        // At either end the activating button becomes disabled. Keep keyboard focus in this pager.
        if (!button.IsEnabled && pager.CanPage)
            _ = (pager.HasPrevious ? PreviousPage : NextPage).Focus();
    }
}
