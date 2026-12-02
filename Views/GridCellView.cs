using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SqlStudio.Services;
using SqlStudio.ViewModels;

namespace SqlStudio.Views;

/// <summary>
/// One cell of the result grid. It repaints itself when its row changes, so a clicked cell is outlined and edited,
/// new and deleted rows are tinted without rebuilding the grid.
/// </summary>
public sealed class GridCellView : Border
{
    static readonly IBrush EditedBrush = new SolidColorBrush(Color.Parse("#F5A524"), 0.24);
    static readonly IBrush AddedBrush = new SolidColorBrush(Color.Parse("#27AE60"), 0.14);
    static readonly IBrush DeletedBrush = new SolidColorBrush(Color.Parse("#E5484D"), 0.16);

    readonly GridRow _row;
    readonly int _column;
    readonly ResultSetViewModel _vm;
    readonly string _type;
    readonly TextBlock _text;

    public GridCellView(GridRow row, int column, ResultSetViewModel vm)
    {
        _row = row;
        _column = column;
        _vm = vm;
        _type = vm.Data.Columns[column].TypeName;
        _text = new TextBlock
        {
            Margin = new Thickness(9, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = CellFormatter.IsNumeric(_type) ? TextAlignment.Right : TextAlignment.Left,
        };
        Child = _text;
        BorderThickness = new Thickness(1.5); // always present, so outlining the clicked cell never shifts the text
        BorderBrush = Brushes.Transparent;
        // No Refresh here: the grid attaches every cell straight away, and OnAttachedToVisualTree paints it (with the theme resources in reach).
        ActualThemeVariantChanged += (_, _) => Refresh();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _row.PropertyChanged += OnRowChanged;
        _vm.PropertyChanged += OnVmChanged;
        Refresh(); // the row may have changed while this cell was off screen
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _row.PropertyChanged -= OnRowChanged;
        _vm.PropertyChanged -= OnVmChanged;
    }

    void OnRowChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    void Refresh()
    {
        RefreshText();
        RefreshBackground();
    }

    void RefreshText()
    {
        var value = _row[_column];
        var unassigned = !_row.IsAssigned(_column);
        var emptyText = !unassigned && value is "";
        var dim = value is null || unassigned || emptyText;

        // NULL and an empty string look different: NULL is shown as NULL, an empty string as (empty), both muted
        _text.Text = unassigned ? (_vm.IsIdentity(_column) ? "(auto)" : "(default)") : emptyText ? "(empty)" : CellFormatter.Format(value, _type);
        _text.FontStyle = dim ? FontStyle.Italic : FontStyle.Normal;
        _text.TextDecorations = _row.State == RowState.Deleted ? TextDecorations.Strikethrough : null;
        if (dim && this.TryFindResource("MutedText", ActualThemeVariant, out var muted) && muted is IBrush mutedBrush)
            _text.Foreground = mutedBrush;
        else
            _text.ClearValue(TextBlock.ForegroundProperty);
    }

    void RefreshBackground()
    {
        Background = _row.State switch
        {
            RowState.Deleted => DeletedBrush,
            RowState.Added => AddedBrush,
            RowState.Modified when _row.IsChanged(_column) => EditedBrush,
            _ => _vm.InBlock(_row, _column) ? BlockTint() : ColumnTint(),
        };
        BorderBrush = Brushes.Transparent; // the selection is shown by the tint alone
    }

    /// <summary>A soft accent wash down the whole column when it has been selected.</summary>
    IBrush ColumnTint() =>
        _vm.ColumnSelection == _column && this.TryFindResource("AccentBrush", ActualThemeVariant, out var accent) && accent is ISolidColorBrush solid
            ? Tint(solid.Color, 0.16)
            : Brushes.Transparent;

    /// <summary>The cells a copy will take, when more than one is selected.</summary>
    IBrush BlockTint() =>
        this.TryFindResource("AccentBrush", ActualThemeVariant, out var accent) && accent is ISolidColorBrush solid ? Tint(solid.Color, 0.26) : Brushes.Transparent;

    public GridRow Row => _row;
    public int Column => _column;

    void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ResultSetViewModel.ColumnSelection) or nameof(ResultSetViewModel.RangeVersion))
            RefreshBackground(); // a click or drag only moves the selection; the text stays
    }

    static IBrush Tint(Color color, double opacity) => new SolidColorBrush(color, opacity);
}
