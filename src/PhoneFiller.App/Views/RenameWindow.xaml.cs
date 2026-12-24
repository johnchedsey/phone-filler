using System.Windows;
using System.Windows.Controls;
using PhoneFiller.Core.Device;

namespace PhoneFiller.App.Views;

/// <summary>Asks for a new file or folder name.</summary>
public partial class RenameWindow : Window
{
    public RenameWindow(string name, bool isFolder)
    {
        InitializeComponent();
        DuplicateNote.Visibility = isFolder ? Visibility.Collapsed : Visibility.Visible;
        NameBox.Text = name;
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            // Like Explorer: the extension isn't selected, so typing keeps it.
            NameBox.Select(0, name.Length - (isFolder ? 0 : Path.GetExtension(name).Length));
        };
    }

    public string NewName => NameBox.Text.Trim();

    private void NameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var problem = PhoneFileManager.NameProblem(NameBox.Text);
        Problem.Text = problem ?? "";
        OkButton.IsEnabled = problem == null;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
