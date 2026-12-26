using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Input;
using PhoneFiller.App.ViewModels;
using PhoneFiller.Core.Device;

namespace PhoneFiller.App.Views;

public partial class DeviceView : UserControl
{
    public DeviceView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is DeviceViewModel old) { old.PropertyChanged -= OnVmPropertyChanged; old.SelectionRebuilt -= SelectRows; }
            if (e.NewValue is DeviceViewModel vm) { vm.PropertyChanged += OnVmPropertyChanged; vm.SelectionRebuilt += SelectRows; }
        };
    }

    private void SelectRows(IReadOnlyList<FolderEntry> rows)
    {
        foreach (var r in rows)
            if (!EntryList.SelectedItems.Contains(r)) EntryList.SelectedItems.Add(r);
    }

    private DeviceViewModel? Vm => DataContext as DeviceViewModel;

    // The WiFi result line sits under the steps; scroll it into view so a click always shows its outcome.
    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DeviceViewModel.WifiStatus) && !string.IsNullOrEmpty(Vm?.WifiStatus))
            Dispatcher.BeginInvoke(() => WifiStatusText.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void Entries_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: FolderEntry entry }) Vm?.OpenEntryCommand.Execute(entry);
    }

    /// <summary>Enter opens the folder the keyboard is on; Backspace goes up, to the folder just left.</summary>
    private async void Entries_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Enter && e.OriginalSource is ListBoxItem { DataContext: FolderEntry { IsDirectory: true } entry })
        {
            e.Handled = true;
            await vm.OpenEntryCommand.ExecuteAsync(entry);
            KeyboardSupport.FocusRow(EntryList, null);
        }
        else if (e.Key == Key.Back)
        {
            e.Handled = true;
            var from = vm.CurrentPath;
            await vm.UpCommand.ExecuteAsync(null);
            KeyboardSupport.FocusRow(EntryList, vm.Entries.FirstOrDefault(x => RemotePath.IsSame(x.FullPath, from)));
        }
    }

    private void Discovered_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DiscoveredList.SelectedItem is not MdnsService m) return;
        Vm?.UseDiscoveredCommand.Execute(m);
        e.Handled = true;
    }

    private void Entries_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        Vm?.SetSelection(((ListBox)sender).SelectedItems.OfType<FolderEntry>().ToList());

    // A send from Explorer may have started or finished since: look again whether the phone is free.
    private void Entries_ContextMenuOpening(object sender, ContextMenuEventArgs e) => Vm?.ManageStateChanged();

    private void Discovered_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DiscoveredList.SelectedItem is MdnsService m) Vm?.UseDiscoveredCommand.Execute(m);
    }
}
