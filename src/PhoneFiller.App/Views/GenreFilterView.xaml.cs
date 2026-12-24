using System.Windows.Controls;
using System.Windows.Input;
using PhoneFiller.App.ViewModels;

namespace PhoneFiller.App.Views;

/// <summary>Include/exclude genre list; its DataContext is a <see cref="GenreFilterList"/>.</summary>
public partial class GenreFilterView : UserControl
{
    public GenreFilterView() => InitializeComponent();

    private void Genres_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter) || e.OriginalSource is not ListBoxItem { DataContext: GenreFacet genre }) return;
        genre.CycleCommand.Execute(null);
        e.Handled = true;
    }
}
