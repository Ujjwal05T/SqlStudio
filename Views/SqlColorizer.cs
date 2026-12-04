using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using SqlStudio.Services;

namespace SqlStudio.Views;

/// <summary>
/// Colours the query text the way SSMS does. AvaloniaEdit asks for one line at a time and only for lines on screen, so a file of any
/// size stays cheap: the only whole-file work is a quick scan for open comments and strings, remembered per line and redone from the
/// edited line onward after a change.
/// </summary>
public sealed class SqlColorizer : DocumentColorizingTransformer
{
    // Past this a line is shown plain beyond the cut: a minified script on one line would otherwise make every repaint slow.
    const int MaxColouredColumns = 20_000;

    readonly TextDocument _document;
    readonly List<SqlLineState> _starts = [SqlLineState.Code]; // _starts[i] is the state at the start of line i + 1
    Dictionary<SqlToken, IBrush> _brushes = [];

    public SqlColorizer(TextDocument document)
    {
        _document = document;
        document.Changing += (_, e) => Invalidate(document.GetLineByOffset(Math.Min(e.Offset, document.TextLength)).LineNumber);
    }

    /// <summary>Takes the colours of a theme. The caller repaints the editor afterwards.</summary>
    public void SetColors(EditorColors colors)
    {
        _brushes = Enum.GetValues<SqlToken>().ToDictionary(t => t, t => (IBrush)new SolidColorBrush(Color.Parse(colors.For(t))).ToImmutable());
    }

    void Invalidate(int fromLine)
    {
        // starts for lines after the edited one are stale; the start of the edited line itself is still right
        if (_starts.Count > fromLine)
            _starts.RemoveRange(fromLine, _starts.Count - fromLine);
    }

    SqlLineState StartOf(int lineNumber)
    {
        while (_starts.Count < lineNumber)
        {
            var previous = _starts.Count; // line number whose end state we need
            var line = _document.GetLineByNumber(previous);
            _starts.Add(SqlSyntax.Advance(_document.GetText(line.Offset, line.Length), _starts[previous - 1]));
        }
        return _starts[lineNumber - 1];
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        if (line.Length == 0 || _brushes.Count == 0)
            return;
        var text = _document.GetText(line.Offset, Math.Min(line.Length, MaxColouredColumns));
        var offset = line.Offset;
        SqlSyntax.Tokenize(text, StartOf(line.LineNumber), (start, length, token) =>
        {
            var brush = _brushes[token];
            ChangeLinePart(offset + start, offset + start + length, element => element.TextRunProperties.SetForegroundBrush(brush));
        });
    }
}
