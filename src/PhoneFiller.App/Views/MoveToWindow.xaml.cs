using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PhoneFiller.Core.Device;

namespace PhoneFiller.App.Views;

/// <summary>Picks a folder inside the target to move things into. The moved items aren't offered, nor
/// protected folders, except to open one that holds unlocked folders.</summary>
public partial class MoveToWindow : Window
{
    private readonly IDeviceClient _device;
    private readonly string _serial;
    private readonly string _target;
    private readonly IReadOnlyList<string> _protected;
    private readonly IReadOnlyList<string> _unlocked;
    private readonly IReadOnlyList<string> _moving;
    private string _path;
    private bool _loading;

    public MoveToWindow(IDeviceClient device, string serial, string target, IReadOnlyList<string> protectedFolders,
        IReadOnlyList<string> unlockedFolders, IReadOnlyList<string> moving, string startPath)
    {
        InitializeComponent();
        (_device, _serial, _target, _protected, _unlocked, _moving) = (device, serial, target, protectedFolders, unlockedFolders, moving);
        _path = RemotePath.IsSameOrInside(startPath, target) ? startPath : target;
        What.Text = moving.Count == 1 ? $"Move \"{RemotePath.FileName(moving[0])}\" to:" : $"Move {moving.Count:N0} items to:";
        Loaded += async (_, _) => { await OpenAsync(_path); KeyboardSupport.FocusRow(Folders, null); };
    }

    /// <summary>The folder chosen: the highlighted one, or the one being viewed.</summary>
    public string Destination { get; private set; } = "";

    private string Chosen => Folders.SelectedItem is RemoteEntry e ? e.FullPath : _path;

    private async Task OpenAsync(string path)
    {
        if (_loading) return;
        _loading = true;
        MoveButton.IsEnabled = UpButton.IsEnabled = false;
        string? error = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var list = await _device.ListDirectoryAsync(_serial, path, cts.Token);
            _path = path;
            PathText.Text = path;
            Folders.ItemsSource = list.Where(e => e.IsDirectory && (ProtectedPaths.Locking(e.FullPath, _protected, _unlocked) == null ||
                                                                  ProtectedPaths.ContainsUnlocked(e.FullPath, _unlocked)) &&
                                                  !_moving.Any(m => RemotePath.IsSame(m, e.FullPath))).ToList();
        }
        catch (OperationCanceledException) { error = "The phone didn't answer."; }
        catch (Exception ex) { error = "Cannot open folder: " + ex.Message; }
        finally { _loading = false; }
        UpdateState();
        if (error != null) Status.Text = error;
    }

    private void UpdateState()
    {
        var why = PhoneFileManager.DestinationBlockedReason(_moving, Chosen, _target, _protected, _unlocked);
        MoveButton.IsEnabled = !_loading && why == null && PathText.Text.Length > 0;
        UpButton.IsEnabled = !_loading && !RemotePath.IsSame(_path, _target);
        Status.Text = why ?? $"Moves to {Chosen}. Double-click or Enter opens a folder, Backspace goes up.";
    }

    private async void Up_Click(object sender, RoutedEventArgs e) => await OpenAsync(RemotePath.Parent(_path));

    private async void Folders_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Folders.SelectedItem is RemoteEntry entry) await OpenAsync(entry.FullPath);
    }

    private async void Folders_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.OriginalSource is ListBoxItem { DataContext: RemoteEntry entry })
        {
            e.Handled = true;
            await OpenAsync(entry.FullPath);
            KeyboardSupport.FocusRow(Folders, null);
        }
        else if (e.Key == Key.Back)
        {
            e.Handled = true;
            if (RemotePath.IsSame(_path, _target)) return;
            var from = _path;
            await OpenAsync(RemotePath.Parent(_path));
            KeyboardSupport.FocusRow(Folders, Folders.Items.OfType<RemoteEntry>().FirstOrDefault(x => RemotePath.IsSame(x.FullPath, from)));
        }
    }

    private void Folders_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading) UpdateState();
    }

    private void Move_Click(object sender, RoutedEventArgs e)
    {
        Destination = Chosen;
        DialogResult = true;
    }
}
