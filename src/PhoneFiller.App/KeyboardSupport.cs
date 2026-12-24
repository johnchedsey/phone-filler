using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PhoneFiller.App;

/// <summary>App-wide keyboard behaviour that WPF doesn't have by itself (WCAG 2.1.1, 2.1.2 and 2.4.3).</summary>
public static class KeyboardSupport
{
    public static void Register()
    {
        EventManager.RegisterClassHandler(typeof(DataGrid), UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnGridPreviewKeyDown));
        EventManager.RegisterClassHandler(typeof(ButtonBase), Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnButtonLostFocus));
    }

    /// <summary>
    /// Tab leaves a grid instead of walking through every cell of thousands of rows; the arrow keys move inside it. The
    /// move starts from the grid itself, with its inside closed for a moment, or WPF would step to the next cell.
    /// </summary>
    private static void OnGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Tab || Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift)) return;
        var grid = (DataGrid)sender;
        var back = Keyboard.Modifiers == ModifierKeys.Shift;
        var mode = KeyboardNavigation.GetTabNavigation(grid);
        KeyboardNavigation.SetTabNavigation(grid, KeyboardNavigationMode.None);
        try { e.Handled = grid.MoveFocus(new TraversalRequest(back ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next)); }
        finally { KeyboardNavigation.SetTabNavigation(grid, mode); }
    }

    /// <summary>
    /// A button that greys out while it works drops the focus to the page. It gets it back when it is enabled again,
    /// unless the user has moved on to something else.
    /// </summary>
    private static void OnButtonLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not ButtonBase { IsEnabled: false } button || e.OriginalSource != sender) return;
        button.IsEnabledChanged += Restore;

        void Restore(object s, DependencyPropertyChangedEventArgs args)
        {
            button.IsEnabledChanged -= Restore;
            button.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (!button.IsVisible || Window.GetWindow(button) is not { IsActive: true }) return;
                if (FocusFellFrom(button)) button.Focus();
            });
        }
    }

    /// <summary>True when nothing has the keyboard, or only something around the element (the page, the window).</summary>
    private static bool FocusFellFrom(Visual element) =>
        Keyboard.FocusedElement is null || (Keyboard.FocusedElement is Visual v && v.IsAncestorOf(element));

    /// <summary>
    /// Call just before a grid's rows are replaced (sorted, filtered, a row removed). If the keyboard is in the grid, it goes
    /// back to the same row and column afterwards, or to the row that took its place.
    /// </summary>
    /// <param name="idOf">What identifies a row, as the new rows may be new objects.</param>
    public static void KeepPlace(DataGrid grid, Func<object, string?> idOf)
    {
        if (!grid.IsKeyboardFocusWithin || grid.CurrentCell is not { IsValid: true, Item: { } item, Column: { } column }) return;
        var id = idOf(item);
        var index = grid.Items.IndexOf(item);
        grid.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!grid.IsVisible || !(FocusFellFrom(grid) || grid.IsKeyboardFocusWithin)) return;
            if (grid.Items.Count == 0) { grid.Focus(); return; }
            var row = grid.Items.Cast<object>().FirstOrDefault(x => idOf(x) == id) ?? grid.Items[Math.Clamp(index, 0, grid.Items.Count - 1)];
            grid.SelectedItem = row;
            grid.ScrollIntoView(row, column);
            grid.UpdateLayout();
            grid.CurrentCell = new DataGridCellInfo(row, column);
            if (column.GetCellContent(row)?.Parent is DataGridCell cell) cell.Focus(); else grid.Focus();
        });
    }

    /// <summary>
    /// Puts the keyboard on a list row (without selecting it) after the list was refilled. Posted, because the list must
    /// have taken in the change first.
    /// </summary>
    public static void FocusRow(ListBox list, object? item) => list.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
    {
        item ??= list.Items.Count > 0 ? list.Items[0] : null;
        if (item == null) { list.Focus(); return; }
        list.ScrollIntoView(item);
        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem row) row.Focus(); else list.Focus();
    });
}
