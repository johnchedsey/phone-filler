using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace PhoneFiller.App.Views;

/// <summary>
/// Makes a column as wide as its longest entry: by double-clicking the line between two headings, or from the grid's menu.
/// WPF's own version only measures the rows on screen (and leaves the width on Auto, so it changes while scrolling).
/// </summary>
public sealed class ColumnFitter
{
    /// <summary>How many of the longest-looking entries are measured exactly.</summary>
    private const int Candidates = 20;

    /// <summary>The left and right borders of a cell.</summary>
    private const double CellBorders = 2;

    /// <summary>The heading's right border plus its sort arrow. The arrow always gets room, so sorting later cuts nothing off.</summary>
    private const double HeadingExtras = 1 + 10;

    private readonly DataGrid _grid;

    public ColumnFitter(DataGrid grid)
    {
        _grid = grid;
        // Bubbles up after WPF's own handler has set the column to Auto, so the width set here is the one that stays.
        grid.MouseDoubleClick += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && ColumnAtDivider(e.OriginalSource as DependencyObject) is { } column) Fit(column);
        };
    }

    /// <summary>For a grid's menu: the current cell's column, so it doesn't need the mouse.</summary>
    public static string MenuLabel(DataGrid grid) => grid.CurrentColumn is { } c ? $"Fit {c.Header} column to its longest entry" : "Fit this column to its longest entry";

    public void FitCurrent()
    {
        if (_grid.CurrentColumn is { } column) Fit(column);
    }

    /// <summary>The column whose right edge was clicked. Each heading has a grip at both ends; the left one belongs to the column before it.</summary>
    private DataGridColumn? ColumnAtDivider(DependencyObject? source)
    {
        if (VisualTree.Ancestor<Thumb>(source, _grid) is not { TemplatedParent: DataGridColumnHeader { Column: { } column } } grip) return null;
        if (grip.Name == "PART_RightHeaderGripper") return column;
        return _grid.Columns.Where(c => c.Visibility == Visibility.Visible && c.DisplayIndex < column.DisplayIndex).MaxBy(c => c.DisplayIndex);
    }

    private void Fit(DataGridColumn column)
    {
        var width = HeadingWidth(column);
        if (column is DataGridBoundColumn { Binding: Binding binding } bound)
            foreach (var item in LongestLooking(binding))
                width = Math.Max(width, EntryWidth(bound, item));
        column.Width = new DataGridLength(Math.Ceiling(width));
    }

    private double HeadingWidth(DataGridColumn column)
    {
        var padding = (Application.Current.TryFindResource(typeof(DataGridColumnHeader)) as Style)?.Setters.OfType<Setter>()
            .FirstOrDefault(s => s.Property == Control.PaddingProperty)?.Value is Thickness t ? t : new Thickness(5, 4, 5, 4);
        var text = NewTextBlock();
        text.Text = column.Header?.ToString() ?? "";
        return Measure(text) + padding.Left + padding.Right + HeadingExtras;
    }

    /// <summary>Measures an entry the way its cell shows it, with the column's own style (e.g. bold sources in the queue).</summary>
    private double EntryWidth(DataGridBoundColumn column, object item)
    {
        var text = NewTextBlock();
        text.DataContext = item;
        text.Style = column.ElementStyle;
        text.SetBinding(TextBlock.TextProperty, column.Binding);
        return Measure(text) + CellBorders;
    }

    private TextBlock NewTextBlock()
    {
        var text = new TextBlock { Language = _grid.Language };
        TextElement.SetFontFamily(text, _grid.FontFamily);
        TextElement.SetFontSize(text, _grid.FontSize);
        TextOptions.SetTextFormattingMode(text, TextOptions.GetTextFormattingMode(_grid));
        return text;
    }

    private static double Measure(TextBlock text)
    {
        text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return text.DesiredSize.Width;
    }

    /// <summary>
    /// Laying out 50k+ texts would freeze the window, so this adds up character widths to find the few entries that can be
    /// the longest. Only those are measured properly.
    /// </summary>
    private List<object> LongestLooking(Binding binding)
    {
        var path = binding.Path.Path.Split('.');
        var culture = _grid.Language.GetSpecificCulture();
        var format = binding.StringFormat is { Length: > 0 } f ? (f.Contains('{') ? f : $"{{0:{f}}}") : "{0}";
        var widths = new CharWidths(new Typeface(_grid.FontFamily, _grid.FontStyle, _grid.FontWeight, _grid.FontStretch), _grid.FontSize);
        var properties = new Dictionary<(Type, string), PropertyInfo?>();
        var seen = new HashSet<string>();
        var longest = new PriorityQueue<object, double>(); // the shortest of the candidates comes out first

        foreach (var item in _grid.Items)
        {
            object? value = item;
            foreach (var name in path)
            {
                if (value == null) break;
                var key = (value.GetType(), name);
                if (!properties.TryGetValue(key, out var property)) properties[key] = property = key.Item1.GetProperty(name);
                value = property?.GetValue(value);
            }
            if (binding.Converter != null) value = binding.Converter.Convert(value, typeof(string), binding.ConverterParameter, culture);
            var text = string.Format(culture, format, value);
            if (text.Length == 0 || !seen.Add(text)) continue;

            var width = widths.Of(text);
            if (longest.Count < Candidates) longest.Enqueue(item, width);
            else longest.EnqueueDequeue(item, width);
        }
        return longest.UnorderedItems.Select(x => x.Element).ToList();
    }

    /// <summary>Approximate text widths: the sum of each character's own width, looked up once per character.</summary>
    private sealed class CharWidths(Typeface typeface, double fontSize)
    {
        private readonly Dictionary<char, double> _known = [];

        public double Of(string text)
        {
            double sum = 0;
            foreach (var c in text)
            {
                if (!_known.TryGetValue(c, out var width)) _known[c] = width = Measure(c);
                sum += width;
            }
            return sum;
        }

        private double Measure(char c) => char.IsSurrogate(c)
            ? fontSize * 0.7 // half of an emoji or a rare character
            : new FormattedText(c.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, fontSize, Brushes.Black, 1)
                .WidthIncludingTrailingWhitespace;
    }
}
