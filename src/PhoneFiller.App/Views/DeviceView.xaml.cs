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
            if (e.OldValue is DeviceViewModel old) old.PropertyChanged -= OnVmPropertyChanged;
            if (e.NewValue is DeviceViewModel vm) vm.PropertyChanged += OnVmPropertyChanged;
        };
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
        if (sender is ListBox { SelectedItem: RemoteEntry entry }) Vm?.OpenEntryCommand.Execute(entry);
    }

    private void Discovered_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DiscoveredList.SelectedItem is MdnsService m) Vm?.UseDiscoveredCommand.Execute(m);
    }
}
