using System.Windows.Controls;
using System.Windows.Input;
using PhoneFiller.App.ViewModels;
using PhoneFiller.Core.Device;

namespace PhoneFiller.App.Views;

public partial class DeviceView : UserControl
{
    public DeviceView() => InitializeComponent();

    private DeviceViewModel? Vm => DataContext as DeviceViewModel;

    private void Entries_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: RemoteEntry entry }) Vm?.OpenEntryCommand.Execute(entry);
    }

    private void Discovered_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DiscoveredList.SelectedItem is MdnsEntry m) Vm?.UseDiscoveredCommand.Execute(m);
    }
}
