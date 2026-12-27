using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace HardwareTest.Authoring;

public partial class StepPaletteView : UserControl
{
    public StepPaletteView()
    {
        InitializeComponent();
        // A new search starts at its best match, not at the offset of the longer list before it.
        SearchBox.TextChanged += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (RecipeList.SelectedItem is { } selected) RecipeList.ScrollIntoView(selected);
            else if (RecipeList.Scroll is { } scroll) scroll.Offset = default;
        }, DispatcherPriority.Loaded);
    }

    public event EventHandler? InsertRequested;
    private void OnCancel(object? sender, RoutedEventArgs e) => (TopLevel.GetTopLevel(this) as Window)?.Close();
    private void OnInsert(object? sender, RoutedEventArgs e) => InsertRequested?.Invoke(this, EventArgs.Empty);
    private void OnClearSearch(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AuthoringWorkspaceViewModel vm) return;
        vm.RecipeSearch = string.Empty;
        _ = SearchBox.Focus();
    }
    internal void FocusSearch() => SearchBox.Focus();
}
