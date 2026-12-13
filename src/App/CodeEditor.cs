using System.Drawing;
using System.Text;
using System.Text.RegularExpressions;

namespace ScoStudio.App;

internal readonly record struct Spot(int Line, int Column) : IComparable<Spot>
{
    public int CompareTo(Spot o) => Line != o.Line ? Line.CompareTo(o.Line) : Column.CompareTo(o.Column);
    public static bool operator <(Spot a, Spot b) => a.CompareTo(b) < 0;
    public static bool operator >(Spot a, Spot b) => a.CompareTo(b) > 0;
}

internal sealed record Marker(int Line, int Column, bool IsError);

/// <summary>A code editor that only draws the lines on screen, so the largest game scripts open at once.</summary>
internal sealed partial class CodeEditor : Control
{
    private sealed record Edit(Spot Start, string Removed, string Inserted, Spot CaretBefore, Spot AnchorBefore, bool Typed);

    private const int Margins = 10;
    private const TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.PreserveGraphicsClipping;

    private readonly VScrollBar _vertical = new() { Dock = DockStyle.Right, Cursor = Cursors.Default };
    private readonly HScrollBar _horizontal = new() { Dock = DockStyle.Bottom, Cursor = Cursors.Default };
    private readonly ListBox _suggestions = new() { Visible = false, IntegralHeight = true, BorderStyle = BorderStyle.FixedSingle, Cursor = Cursors.Default, TabStop = false };
    private readonly System.Windows.Forms.Timer _blink = new() { Interval = 530 };
    private readonly Stack<Edit> _undo = new(), _redo = new();
    private List<string> _lines = [""];
    private List<bool> _inComment = [false]; // whether each line starts inside a /* */ comment
    private Spot _caret, _anchor;
    private int _wantedColumn, _widest, _charWidth = 8, _lineHeight = 18, _wheel;
    private bool _caretShown;
    private int _savedAt, _shownLines;

    public bool ReadOnly { get; init; }
    /// <summary>Turns colouring off.</summary>
    public bool Plain { get; init; }
    public IReadOnlyList<Marker> Markers { get; private set; } = [];
    /// <summary>Extra words offered while typing.</summary>
    public IReadOnlyList<string> Words { get; init; } = [];
    public bool IsModified => _undo.Count != _savedAt;
    public Spot Caret => _caret;
    public int LineCount => _lines.Count;

    public event EventHandler? Edited;
    public event EventHandler? CaretMoved;

    public CodeEditor()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        Dock = DockStyle.Fill;
        BackColor = Theme.Editor;
        ForeColor = Theme.Text;
        Font = new Font("Consolas", 10.5f);
        Cursor = Cursors.IBeam;
        TabStop = true;
        AccessibleRole = AccessibleRole.Text;
        AccessibleName = "Code";
        _suggestions.BackColor = Theme.Panel;
        _suggestions.ForeColor = Theme.Text;
        Controls.AddRange([_suggestions, _vertical, _horizontal]);
        _vertical.ValueChanged += (_, _) => { HideSuggestions(); Invalidate(); };
        _horizontal.ValueChanged += (_, _) => { HideSuggestions(); Invalidate(); };
        _suggestions.MouseClick += (_, _) => { AcceptSuggestion(); Focus(); };
        _blink.Tick += (_, _) => { _caretShown = !_caretShown; InvalidateLine(_caret.Line); };
        Measure();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _blink.Dispose();
        base.Dispose(disposing);
    }

    // ---- Text -------------------------------------------------------------------------------------------------------

    public string Content => string.Join("\r\n", _lines);

    public void Load(string text)
    {
        _lines = [.. text.Replace("\r\n", "\n").Replace("\t", "    ").Split('\n')];
        _inComment = [.. new bool[_lines.Count]];
        _widest = _lines.Max(l => l.Length);
        ScanComments(0, _lines.Count);
        _undo.Clear();
        _redo.Clear();
        _savedAt = 0;
        _caret = _anchor = default;
        Markers = [];
        UpdateScrollBars();
        _vertical.Value = _horizontal.Value = 0;
        Invalidate();
        CaretMoved?.Invoke(this, EventArgs.Empty);
    }

    public void MarkSaved() { _savedAt = _undo.Count; Break(); }

    public void SetMarkers(IReadOnlyList<Marker> markers) { Markers = markers; Invalidate(); }

    public string LineText(int line) => _lines[line];

    private (Spot Start, Spot End) Selection => _caret < _anchor ? (_caret, _anchor) : (_anchor, _caret);
    public bool HasSelection => _caret != _anchor;
    public string SelectedText => TextBetween(Selection.Start, Selection.End);

    private string TextBetween(Spot a, Spot b)
    {
        if (a.Line == b.Line) return _lines[a.Line][a.Column..b.Column];
        var text = new StringBuilder(_lines[a.Line][a.Column..]);
        for (int i = a.Line + 1; i < b.Line; i++) text.Append('\n').Append(_lines[i]);
        return text.Append('\n').Append(_lines[b.Line].AsSpan(0, b.Column)).ToString();
    }

    private static Spot EndOf(Spot start, string text)
    {
        int last = text.LastIndexOf('\n');
        return last < 0 ? start with { Column = start.Column + text.Length } : new Spot(start.Line + text.Count(c => c == '\n'), text.Length - last - 1);
    }

    private void Apply(Spot start, string removed, string inserted)
    {
        var end = EndOf(start, removed);
        string before = _lines[start.Line][..start.Column], after = _lines[end.Line][end.Column..];
        var added = (before + inserted + after).Split('\n');
        _lines.RemoveRange(start.Line, end.Line - start.Line + 1);
        _lines.InsertRange(start.Line, added);
        _inComment.RemoveRange(start.Line + 1, end.Line - start.Line);
        _inComment.InsertRange(start.Line + 1, new bool[added.Length - 1]);
        _widest = Math.Max(_widest, added.Max(l => l.Length));
        ScanComments(start.Line, start.Line + added.Length);
    }

    /// <summary>Replaces the selection. All typing goes through here, so it can all be undone.</summary>
    private void Insert(string text, bool typed = false)
    {
        if (ReadOnly) return;
        var (start, end) = Selection;
        string removed = TextBetween(start, end);
        if (removed.Length == 0 && text.Length == 0) return;
        var edit = new Edit(start, removed, text, _caret, _anchor, typed);
        Apply(start, removed, text);

        // Letters typed in a row are undone together, one word at a time.
        if (typed && removed.Length == 0 && _undo.TryPeek(out var last) && last.Typed && _undo.Count != _savedAt
            && EndOf(last.Start, last.Inserted) == start && !char.IsWhiteSpace(text[0]))
        {
            _undo.Pop();
            edit = last with { Inserted = last.Inserted + text };
        }
        // The saved state can no longer be reached by undoing or redoing.
        if (_undo.Count < _savedAt) _savedAt = -1;
        _undo.Push(edit);
        _redo.Clear();
        _caret = _anchor = EndOf(start, text);
        AfterEdit();
    }

    /// <summary>Makes the next typed letter start a new undo step.</summary>
    private void Break() { if (_undo.TryPop(out var e)) _undo.Push(e with { Typed = false }); }

    public void Undo()
    {
        if (ReadOnly || !_undo.TryPop(out var e)) return;
        Apply(e.Start, e.Inserted, e.Removed);
        _redo.Push(e with { Typed = false });
        (_caret, _anchor) = (e.CaretBefore, e.AnchorBefore);
        AfterEdit();
    }

    public void Redo()
    {
        if (ReadOnly || !_redo.TryPop(out var e)) return;
        Apply(e.Start, e.Removed, e.Inserted);
        _undo.Push(e);
        _caret = _anchor = EndOf(e.Start, e.Inserted);
        AfterEdit();
    }

    private void AfterEdit()
    {
        HideSuggestions();
        UpdateScrollBars();
        Moved();
        Edited?.Invoke(this, EventArgs.Empty);
    }

    public void SelectAll() { _anchor = default; _caret = new Spot(_lines.Count - 1, _lines[^1].Length); Invalidate(); }

    public void Copy()
    {
        string text = HasSelection ? SelectedText : _lines[_caret.Line] + "\n";
        try { if (text.Length > 0) Clipboard.SetText(text.Replace("\n", "\r\n")); }
        catch (System.Runtime.InteropServices.ExternalException) { /* another program is using the clipboard */ }
    }

    public void Cut()
    {
        if (ReadOnly) return;
        Copy();
        if (!HasSelection) { _anchor = new Spot(_caret.Line, 0); _caret = _caret.Line + 1 < _lines.Count ? new Spot(_caret.Line + 1, 0) : new Spot(_caret.Line, _lines[_caret.Line].Length); }
        Insert("");
    }

    public void Paste()
    {
        try { if (Clipboard.ContainsText()) Insert(Clipboard.GetText().Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ")); }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    // ---- Finding ----------------------------------------------------------------------------------------------------

    /// <summary>Selects the next match after the cursor, starting again from the top when needed.</summary>
    public bool FindNext(string text)
    {
        if (text.Length == 0) return false;
        var from = Selection.End;
        for (int i = 0; i <= _lines.Count; i++)
        {
            int line = (from.Line + i) % _lines.Count;
            int at = _lines[line].IndexOf(text, i == 0 ? from.Column : 0, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            Show(line, at, text.Length);
            return true;
        }
        return false;
    }

    public bool GoToLine(Func<string, bool> match)
    {
        int line = _lines.FindIndex(l => match(l));
        if (line < 0) return false;
        Show(line, 0, 0, linesAbove: 1);
        return true;
    }

    /// <summary>Moves to some text and puts its line near the top of the view.</summary>
    public void Show(int line, int column, int length, int linesAbove = 8)
    {
        line = Math.Clamp(line, 0, _lines.Count - 1);
        column = Math.Clamp(column, 0, _lines[line].Length);
        _anchor = new Spot(line, column);
        _caret = new Spot(line, Math.Min(column + length, _lines[line].Length));
        if (line < _vertical.Value || line >= _vertical.Value + VisibleLines - 1) SetScroll(_vertical, line - linesAbove);
        Moved();
    }

    // ---- Suggestions ------------------------------------------------------------------------------------------------

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex WordPattern();

    private string WordBeforeCaret()
    {
        string line = _lines[_caret.Line];
        int start = _caret.Column;
        while (start > 0 && (char.IsAsciiLetterOrDigit(line[start - 1]) || line[start - 1] == '_')) start--;
        return line[start.._caret.Column];
    }

    private void Suggest(bool asked)
    {
        string word = WordBeforeCaret();
        if (ReadOnly || word.Length < (asked ? 1 : 3) || char.IsAsciiDigit(word[0]) || (!asked && IsInTextOrComment(_caret))) { HideSuggestions(); return; }
        var own = _lines.SelectMany(l => WordPattern().Matches(l).Select(m => m.Value)).Where(w => w.Length > 3 && w != word);
        var found = own.Concat(Words).Distinct()
            .Where(w => w.Contains(word, StringComparison.OrdinalIgnoreCase))
            .OrderBy(w => !w.StartsWith(word, StringComparison.OrdinalIgnoreCase)).ThenBy(w => w.Length).ThenBy(w => w, StringComparer.Ordinal).Take(60).ToArray();
        if (found.Length == 0 || (found.Length == 1 && found[0] == word)) { HideSuggestions(); return; }

        _suggestions.BeginUpdate();
        _suggestions.Items.Clear();
        _suggestions.Items.AddRange(found);
        _suggestions.SelectedIndex = 0;
        _suggestions.EndUpdate();
        _suggestions.Font = Font;
        int rows = Math.Min(found.Length, 9);
        _suggestions.Size = new Size(Math.Min(found.Max(w => w.Length) + 4, 60) * _charWidth, rows * _suggestions.ItemHeight + 4);
        var at = PointOf(_caret with { Column = _caret.Column - word.Length });
        int below = at.Y + _lineHeight;
        _suggestions.Location = new Point(Math.Min(at.X, Math.Max(0, ClientSize.Width - _suggestions.Width - 24)),
            below + _suggestions.Height < ClientSize.Height - 20 ? below : at.Y - _suggestions.Height);
        _suggestions.Visible = true;
    }

    private void HideSuggestions() { if (_suggestions.Visible) _suggestions.Visible = false; }

    private void AcceptSuggestion()
    {
        if (_suggestions.SelectedItem is not string word) return;
        _anchor = _caret with { Column = _caret.Column - WordBeforeCaret().Length };
        Break();
        Insert(word);
    }

    // ---- Keyboard ---------------------------------------------------------------------------------------------------

    protected override bool IsInputKey(Keys key) => (key & Keys.KeyCode) is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Tab or Keys.Home or Keys.End
        || (key == Keys.Escape && _suggestions.Visible) || base.IsInputKey(key);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        e.Handled = e.SuppressKeyPress = _suggestions.Visible && SuggestionKey(e.KeyCode) || Command(e);
    }

    private bool SuggestionKey(Keys key)
    {
        int count = _suggestions.Items.Count;
        switch (key)
        {
            case Keys.Down: _suggestions.SelectedIndex = (_suggestions.SelectedIndex + 1) % count; return true;
            case Keys.Up: _suggestions.SelectedIndex = (_suggestions.SelectedIndex + count - 1) % count; return true;
            case Keys.Enter or Keys.Tab: AcceptSuggestion(); return true;
            case Keys.Escape: HideSuggestions(); return true;
            default: return false;
        }
    }

    private bool Command(KeyEventArgs e)
    {
        bool shift = e.Shift;
        string line = _lines[_caret.Line];
        switch (e.KeyCode)
        {
            case Keys.Left when HasSelection && !shift && !e.Control: MoveTo(Selection.Start, false); return true;
            case Keys.Right when HasSelection && !shift && !e.Control: MoveTo(Selection.End, false); return true;
            case Keys.Left: MoveTo(e.Control ? WordLeft(_caret) : Previous(_caret), shift); return true;
            case Keys.Right: MoveTo(e.Control ? WordRight(_caret) : Next(_caret), shift); return true;
            case Keys.Up when e.Control: SetScroll(_vertical, _vertical.Value - 1); return true;
            case Keys.Down when e.Control: SetScroll(_vertical, _vertical.Value + 1); return true;
            case Keys.Up: MoveLines(-1, shift); return true;
            case Keys.Down: MoveLines(1, shift); return true;
            case Keys.PageUp: MoveLines(-(VisibleLines - 1), shift); return true;
            case Keys.PageDown: MoveLines(VisibleLines - 1, shift); return true;
            case Keys.Home when e.Control: MoveTo(default, shift); return true;
            case Keys.End when e.Control: MoveTo(new Spot(_lines.Count - 1, _lines[^1].Length), shift); return true;
            case Keys.Home:
                int text = line.Length - line.TrimStart().Length;
                MoveTo(_caret with { Column = _caret.Column == text ? 0 : text }, shift);
                return true;
            case Keys.End: MoveTo(_caret with { Column = line.Length }, shift); return true;
            case Keys.Back when !ReadOnly:
                if (!HasSelection)
                {
                    // Inside the indentation, go back a whole step.
                    bool indent = _caret.Column > 0 && line[.._caret.Column].All(c => c == ' ');
                    _anchor = e.Control ? WordLeft(_caret) : indent ? _caret with { Column = (_caret.Column - 1) / 4 * 4 } : Previous(_caret);
                }
                bool wasOpen = _suggestions.Visible;
                Insert("");
                if (wasOpen) Suggest(asked: false);
                return true;
            case Keys.Delete when !ReadOnly:
                if (!HasSelection) _anchor = e.Control ? WordRight(_caret) : Next(_caret);
                Insert("");
                return true;
            case Keys.Enter when !ReadOnly:
                string left = _lines[Selection.Start.Line][..Selection.Start.Column];
                int depth = left.Length - left.TrimStart().Length + (left.TrimEnd().EndsWith('{') ? 4 : 0);
                Insert("\n" + new string(' ', depth));
                return true;
            case Keys.Tab when !ReadOnly && !e.Control:
                if (Selection.Start.Line != Selection.End.Line || shift) Indent(shift);
                else Insert(new string(' ', 4 - Selection.Start.Column % 4));
                return true;
            case Keys.Space when e.Control: Suggest(asked: true); return true;
            case Keys.A when e.Control: SelectAll(); return true;
            case Keys.C or Keys.Insert when e.Control: Copy(); return true;
            case Keys.X when e.Control: Cut(); return true;
            case Keys.V when e.Control: Paste(); return true;
            case Keys.Insert when shift: Paste(); return true;
            case Keys.Z when e.Control && !shift: Undo(); return true;
            case Keys.Y when e.Control: Redo(); return true;
            case Keys.Z when e.Control: Redo(); return true;
            default: return false;
        }
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        if (e.Handled || ReadOnly || char.IsControl(e.KeyChar)) return;
        e.Handled = true;
        // A closing brace on an empty line goes back one step.
        string before = _lines[_caret.Line][.._caret.Column];
        if (e.KeyChar == '}' && !HasSelection && before.Length >= 4 && before.All(c => c == ' ')) _anchor = _caret with { Column = _caret.Column - 4 };
        Insert(e.KeyChar.ToString(), typed: true);
        if (char.IsAsciiLetterOrDigit(e.KeyChar) || e.KeyChar == '_') Suggest(asked: false);
    }

    private void Indent(bool back)
    {
        var (start, end) = Selection;
        int last = end.Column == 0 && end.Line > start.Line ? end.Line - 1 : end.Line;
        var changed = Enumerable.Range(start.Line, last - start.Line + 1)
            .Select(i => back ? _lines[i][Math.Min(4, _lines[i].Length - _lines[i].TrimStart(' ').Length)..] : _lines[i].Length == 0 ? "" : "    " + _lines[i]);
        _anchor = new Spot(start.Line, 0);
        _caret = new Spot(last, _lines[last].Length);
        string text = string.Join("\n", changed);
        if (text == SelectedText) return;
        Insert(text);
        _anchor = new Spot(start.Line, 0);
        Invalidate();
    }

    // ---- Moving -----------------------------------------------------------------------------------------------------

    private Spot Previous(Spot s) => s.Column > 0 ? s with { Column = s.Column - 1 } : s.Line > 0 ? new Spot(s.Line - 1, _lines[s.Line - 1].Length) : s;
    private Spot Next(Spot s) => s.Column < _lines[s.Line].Length ? s with { Column = s.Column + 1 } : s.Line + 1 < _lines.Count ? new Spot(s.Line + 1, 0) : s;

    private static int CharKind(char c) => char.IsLetterOrDigit(c) || c == '_' ? 2 : char.IsWhiteSpace(c) ? 0 : 1;

    private Spot WordLeft(Spot s)
    {
        if (s.Column == 0) return Previous(s);
        string line = _lines[s.Line];
        int i = s.Column;
        while (i > 0 && CharKind(line[i - 1]) == 0) i--;
        if (i > 0) { int kind = CharKind(line[i - 1]); while (i > 0 && CharKind(line[i - 1]) == kind) i--; }
        return s with { Column = i };
    }

    private Spot WordRight(Spot s)
    {
        string line = _lines[s.Line];
        if (s.Column == line.Length) return Next(s);
        int i = s.Column, kind = CharKind(line[i]);
        while (i < line.Length && CharKind(line[i]) == kind) i++;
        while (i < line.Length && CharKind(line[i]) == 0) i++;
        return s with { Column = i };
    }

    private void MoveTo(Spot to, bool select)
    {
        _caret = to;
        if (!select) _anchor = to;
        Break();
        HideSuggestions();
        Moved();
    }

    private void MoveLines(int by, bool select)
    {
        int line = Math.Clamp(_caret.Line + by, 0, _lines.Count - 1), column = _wantedColumn;
        MoveTo(new Spot(line, Math.Min(column, _lines[line].Length)), select);
        _wantedColumn = column;
    }

    private void Moved()
    {
        _wantedColumn = _caret.Column;
        if (_caret.Line < _vertical.Value) SetScroll(_vertical, _caret.Line);
        else if (_caret.Line >= _vertical.Value + VisibleLines) SetScroll(_vertical, _caret.Line - VisibleLines + 1);
        if (_caret.Column < _horizontal.Value) SetScroll(_horizontal, _caret.Column - 8);
        else if (_caret.Column >= _horizontal.Value + VisibleColumns) SetScroll(_horizontal, _caret.Column - VisibleColumns + 8);
        if (Focused) { _caretShown = true; _blink.Stop(); _blink.Start(); }
        Invalidate();
        CaretMoved?.Invoke(this, EventArgs.Empty);
    }

    // ---- Mouse ------------------------------------------------------------------------------------------------------

    private Spot SpotAt(Point p)
    {
        int line = Math.Clamp(_vertical.Value + (int)Math.Floor(p.Y / (double)_lineHeight), 0, _lines.Count - 1);
        int column = (int)Math.Round((p.X - GutterWidth) / (double)_charWidth) + _horizontal.Value;
        return new Spot(line, Math.Clamp(column, 0, _lines[line].Length));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button != MouseButtons.Left && (e.Button != MouseButtons.Right || HasSelection)) return;
        var at = SpotAt(e.Location);
        if (e.Clicks == 2)
        {
            string line = _lines[at.Line];
            int from = at.Column, to = at.Column;
            while (from > 0 && CharKind(line[from - 1]) == 2) from--;
            while (to < line.Length && CharKind(line[to]) == 2) to++;
            MoveTo(at with { Column = from }, false);
            MoveTo(at with { Column = to }, true);
        }
        else MoveTo(at, ModifierKeys.HasFlag(Keys.Shift));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = e.X < GutterWidth ? Cursors.Default : Cursors.IBeam;
        if (e.Button == MouseButtons.Left && e.Clicks == 0 && SpotAt(e.Location) is var at && at != _caret) MoveTo(at, true);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        _wheel += e.Delta * SystemInformation.MouseWheelScrollLines;
        int lines = _wheel / 120;
        _wheel -= lines * 120;
        if (ModifierKeys.HasFlag(Keys.Shift)) SetScroll(_horizontal, _horizontal.Value - lines * 3);
        else SetScroll(_vertical, _vertical.Value - lines);
    }

    // ---- Layout -----------------------------------------------------------------------------------------------------

    private int GutterWidth => Math.Max(4, _lines.Count.ToString().Length + 1) * _charWidth + Margins * 2;
    private int VisibleLines => Math.Max(1, (ClientSize.Height - _horizontal.Height) / _lineHeight);
    private int VisibleColumns => Math.Max(1, (ClientSize.Width - GutterWidth - _vertical.Width) / _charWidth);

    private void Measure()
    {
        _charWidth = Math.Max(1, TextRenderer.MeasureText(new string('0', 100), Font, Size.Empty, Flags).Width / 100);
        _lineHeight = Font.Height + 2;
    }

    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); Measure(); UpdateScrollBars(); }
    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        HideSuggestions();
        UpdateScrollBars();
        // Keep the cursor in view when the problem list opens underneath.
        int below = _caret.Line - _vertical.Value;
        if (below >= VisibleLines && below < _shownLines) SetScroll(_vertical, _caret.Line - VisibleLines + 1);
        _shownLines = VisibleLines;
    }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); _caretShown = true; _blink.Start(); InvalidateLine(_caret.Line); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); _caretShown = false; _blink.Stop(); if (!_suggestions.Focused) HideSuggestions(); InvalidateLine(_caret.Line); }

    private void UpdateScrollBars()
    {
        static void Set(ScrollBar bar, int total, int visible)
        {
            bar.LargeChange = Math.Max(1, visible);
            bar.Maximum = Math.Max(0, total - 1);
            bar.Enabled = total > visible;
            SetScroll(bar, bar.Value);
        }
        // A few spare lines at the end, so the last one is not stuck to the bottom edge.
        Set(_vertical, _lines.Count + (_lines.Count > VisibleLines ? 4 : 0), VisibleLines);
        Set(_horizontal, _widest + 4, VisibleColumns);
    }

    private static void SetScroll(ScrollBar bar, int value) => bar.Value = Math.Clamp(value, 0, Math.Max(0, bar.Maximum - bar.LargeChange + 1));

    private Point PointOf(Spot s) => new(GutterWidth + (s.Column - _horizontal.Value) * _charWidth, (s.Line - _vertical.Value) * _lineHeight);

    private void InvalidateLine(int line) => Invalidate(new Rectangle(0, (line - _vertical.Value) * _lineHeight, ClientSize.Width, _lineHeight));

    // ---- Colours ----------------------------------------------------------------------------------------------------

    [GeneratedRegex("""
        (?<comment>//.*|/\*.*?(?:\*/|$)|^;.*)
        |(?<text>"(?:\\.|[^"\\])*"?)
        |(?<word>\b(?:void|int|float|bool|char|auto|vec3|struct\d+|const|if|else|while|do|for|switch|case|default|break|continue|return|goto|true|false|NULL)\b)
        |(?<native>\b[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+(?=\()|\b(?:WAIT|HASH|VDIST2?|PRINT[A-Z0-9]*)(?=\())
        |(?<function>\b[A-Za-z_][A-Za-z0-9_]*(?=\()|\b(?:sub|loc)_[0-9A-F]+\b)
        |(?<number>\b(?:0x[0-9A-Fa-f]+|\d+(?:\.\d+)?(?:[eE][+-]?\d+)?f?)\b)
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.ExplicitCapture)]
    private static partial Regex Tokens();

    private static readonly (string Group, Color Color)[] Colours =
        [("comment", Theme.Comment), ("text", Theme.String), ("word", Theme.Keyword), ("native", Theme.Native), ("function", Theme.Function), ("number", Theme.Number)];

    private bool EndsInComment(int line)
    {
        string text = _lines[line];
        int at = 0;
        if (_inComment[line])
        {
            at = text.IndexOf("*/", StringComparison.Ordinal);
            if (at < 0) return true;
            at += 2;
        }
        if (text.IndexOf("/*", at, StringComparison.Ordinal) < 0) return false;
        foreach (Match m in Tokens().Matches(text[at..]))
            if (m.Groups["comment"].Success && m.Value.StartsWith("/*", StringComparison.Ordinal) && (m.Length < 4 || !m.Value.EndsWith("*/", StringComparison.Ordinal))) return true;
        return false;
    }

    /// <summary>Updates which lines start inside a comment, going on past the changed lines only while something changes.</summary>
    private void ScanComments(int first, int end)
    {
        for (int i = first; i + 1 < _lines.Count; i++)
        {
            bool open = EndsInComment(i);
            if (i + 1 >= end && _inComment[i + 1] == open) break;
            _inComment[i + 1] = open;
        }
    }

    private IEnumerable<(int Start, int Length, Color Color)> Coloured(int line)
    {
        string text = _lines[line];
        if (Plain) { yield return (0, text.Length, text.StartsWith('#') ? Theme.Accent : text.StartsWith("    ") ? Theme.Function : Theme.Text); yield break; }
        int at = 0;
        if (_inComment[line])
        {
            int close = text.IndexOf("*/", StringComparison.Ordinal);
            at = close < 0 ? text.Length : close + 2;
            if (at > 0) yield return (0, at, Theme.Comment);
        }
        int offset = at;
        foreach (Match m in Tokens().Matches(text[offset..]))
        {
            if (m.Index + offset > at) yield return (at, m.Index + offset - at, Theme.Text);
            yield return (m.Index + offset, m.Length, Colours.First(c => m.Groups[c.Group].Success).Color);
            at = m.Index + offset + m.Length;
        }
        if (at < text.Length) yield return (at, text.Length - at, Theme.Text);
    }

    private bool IsInTextOrComment(Spot s) =>
        Coloured(s.Line).Any(p => (p.Color == Theme.Comment || p.Color == Theme.String) && s.Column > p.Start && s.Column <= p.Start + p.Length);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        int gutter = GutterWidth, first = _vertical.Value + e.ClipRectangle.Top / _lineHeight;
        int last = Math.Min(_lines.Count - 1, _vertical.Value + e.ClipRectangle.Bottom / _lineHeight);
        var (from, to) = Selection;
        using var selection = new SolidBrush(Theme.Selection);
        using var current = new SolidBrush(Theme.CurrentLine);
        using var caret = new SolidBrush(Theme.Text);

        for (int i = first; i <= last; i++)
        {
            int y = (i - _vertical.Value) * _lineHeight;
            string text = _lines[i];
            g.SetClip(new Rectangle(gutter, y, ClientSize.Width - gutter, _lineHeight));
            if (i == _caret.Line && !HasSelection && !ReadOnly) g.FillRectangle(current, gutter, y, ClientSize.Width - gutter, _lineHeight);
            if (HasSelection && i >= from.Line && i <= to.Line)
            {
                int a = i == from.Line ? from.Column : 0, b = i == to.Line ? to.Column : text.Length + 1;
                g.FillRectangle(selection, gutter + (a - _horizontal.Value) * _charWidth, y, (b - a) * _charWidth, _lineHeight);
            }
            foreach (var (start, length, colour) in Coloured(i))
            {
                int a = Math.Max(start, _horizontal.Value), b = Math.Min(start + length, _horizontal.Value + VisibleColumns + 2);
                if (a < b) TextRenderer.DrawText(g, text[a..b], Font, new Point(gutter + (a - _horizontal.Value) * _charWidth, y + 1), colour, Flags);
            }
            var marker = Markers.Where(m => m.Line == i).OrderByDescending(m => m.IsError).FirstOrDefault();
            if (marker is not null)
            {
                int end = marker.Column;
                while (end < text.Length && CharKind(text[end]) == 2) end++;
                using var pen = new Pen(marker.IsError ? Theme.Error : Theme.Warning, 2);
                int x = gutter + (marker.Column - _horizontal.Value) * _charWidth;
                g.DrawLine(pen, x, y + _lineHeight - 1, x + Math.Max(1, end - marker.Column) * _charWidth, y + _lineHeight - 1);
            }
            if (_caretShown && i == _caret.Line) g.FillRectangle(caret, gutter + (_caret.Column - _horizontal.Value) * _charWidth, y, 2, _lineHeight);

            g.ResetClip();
            var number = marker is null ? (i == _caret.Line ? Theme.Text : Theme.Faint) : marker.IsError ? Theme.Error : Theme.Warning;
            TextRenderer.DrawText(g, (i + 1).ToString(), Font, new Rectangle(0, y + 1, gutter - Margins - _charWidth / 2, _lineHeight), number, Flags | TextFormatFlags.Right);
        }
    }
}
