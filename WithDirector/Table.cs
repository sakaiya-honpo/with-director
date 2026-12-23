using System.ComponentModel;
using System.Drawing;
using System.Globalization;

namespace WithDirector;

// A list whose first columns stay in place while the rest slides.
// The last column takes the room that is left. A click on a header sorts; nothing is chosen until the manager chooses.
internal sealed class Table : DataGridView
{
    // one line; without a tag it is a message, not something to choose
    internal sealed record Entry(object Tag, string[] Cells, params (int Column, Color Color)[] Tints);

    bool _picked, _filling, _ascending = true;
    int _sorted = -1;
    readonly int _frozen;

    internal event Action ChosenChanged;
    internal event Action<DataGridViewRow> Confirmed; // Ctrl+Enter on the chosen row

    internal Table(int frozen, params (string Name, int Width)[] columns)
    {
        DoubleBuffered = true;
        Dock = DockStyle.Fill;
        ReadOnly = true;
        AllowUserToAddRows = AllowUserToDeleteRows = AllowUserToResizeRows = RowHeadersVisible = MultiSelect = false;
        SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        StandardTab = true;
        BorderStyle = BorderStyle.None;
        BackgroundColor = Theme.Surface;
        GridColor = Theme.Line;
        CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        EnableHeadersVisualStyles = false;
        ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        ColumnHeadersHeight = 36;
        ColumnHeadersDefaultCellStyle = new()
        {
            BackColor = Theme.Raised, SelectionBackColor = Theme.Raised, ForeColor = Theme.Muted, SelectionForeColor = Theme.Muted,
            Font = Theme.Small, Padding = new Padding(8, 0, 2, 0), Alignment = DataGridViewContentAlignment.MiddleLeft,
            WrapMode = DataGridViewTriState.False,
        };
        DefaultCellStyle = new()
        {
            BackColor = Theme.Surface, SelectionBackColor = Theme.Raised, ForeColor = Theme.Text, SelectionForeColor = Theme.Text,
            Font = Theme.Body, Padding = new Padding(8, 0, 6, 0), Alignment = DataGridViewContentAlignment.MiddleLeft,
            WrapMode = DataGridViewTriState.False,
        };
        RowTemplate.Height = 36;
        foreach (var (name, width) in columns)
        {
            int at = Columns.Add(new DataGridViewTextBoxColumn { HeaderText = name, Width = width, SortMode = DataGridViewColumnSortMode.Programmatic });
            Columns[at].Frozen = at < frozen;
        }
        for (int i = 0; i < frozen; i++) Columns[i].DefaultCellStyle.Font = Theme.Strong;
        _frozen = frozen;
        var last = Columns[^1];
        last.MinimumWidth = columns[^1].Width;
        last.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        _names = columns.Select(column => column.Name).ToArray();
        _widths = columns.Select(column => column.Width).ToArray();
        NameColumns();
        AppText.Renewed(this, NameColumns);
    }

    // shown in the window's language; the cells keep the words they were given
    protected override void OnCellFormatting(DataGridViewCellFormattingEventArgs e)
    {
        if (e.Value is string text) e.Value = AppText.Out(text);
        base.OnCellFormatting(e);
    }

    readonly string[] _names;
    readonly int[] _widths;
    void NameColumns()
    {
        for (int i = 0; i < _names.Length; i++)
        {
            Columns[i].HeaderText = AppText.Out(_names[i]);
            if (!AppText.English && i < _names.Length - 1) Columns[i].Width = _widths[i];
        }
        if (Rows.Count > 0) Widen();
        Invalidate();
    }

    // the widths are made for Japanese
    void Widen()
    {
        if (!AppText.English) return;
        for (int i = 0; i < _names.Length - 1; i++)
            if (_widths[i] <= 160) Columns[i].Width = Math.Clamp(Columns[i].GetPreferredWidth(DataGridViewAutoSizeColumnMode.AllCells, true) + 4, _widths[i], 230);
            else if (i == _painted.Column) Columns[i].Width = _painted.English;
    }

    // a column whose cells are painted by the page cannot be measured here
    (int Column, int English) _painted = (-1, 0);
    internal Table Painted(int column, int english) { _painted = (column, english); return this; }

    internal Table AlignRight(params int[] columns)
    {
        foreach (int column in columns)
        {
            Columns[column].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            Columns[column].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleRight;
        }
        return this;
    }

    internal DataGridViewRow ChosenRow => _picked && SelectedRows.Count == 1 && SelectedRows[0].Tag != null ? SelectedRows[0] : null;
    internal object Chosen => ChosenRow?.Tag;

    // identity: what makes a line the same one after a new reading, so the choice and the place in the list are kept
    internal void Fill(IEnumerable<Entry> entries, Func<object, object> identity = null)
    {
        object chosen = identity != null && Chosen is { } tag ? identity(tag) : null;
        int top = FirstDisplayedScrollingRowIndex;
        _filling = true;
        try
        {
            _picked = false;
            Rows.Clear();
            Rows.AddRange(entries.Select(Build).ToArray());
            SortRows();
            ClearSelection();
            if (chosen != null && Rows.Cast<DataGridViewRow>().FirstOrDefault(row => row.Tag != null && chosen.Equals(identity(row.Tag))) is { } same)
            {
                _picked = true;
                same.Selected = true;
            }
            if (identity != null && top > 0 && top < Rows.Count && DisplayedRowCount(true) > 0) FirstDisplayedScrollingRowIndex = top;
        }
        finally { _filling = false; }
        Widen();
        ChosenChanged?.Invoke();
    }

    internal void InsertFirst(Entry entry, int keep)
    {
        Rows.Insert(0, Build(entry));
        while (Rows.Count > keep) Rows.RemoveAt(Rows.Count - 1);
    }

    DataGridViewRow Build(Entry entry)
    {
        var row = (DataGridViewRow)RowTemplate.Clone();
        row.CreateCells(this, entry.Cells.Cast<object>().ToArray());
        row.Tag = entry.Tag;
        if (entry.Tag == null) Ink(row.DefaultCellStyle, Theme.Muted);
        foreach (var (column, color) in entry.Tints) Ink(row.Cells[column].Style, color);
        return row;
    }

    static void Ink(DataGridViewCellStyle style, Color color) => style.ForeColor = style.SelectionForeColor = color;

    // ---------------------------------------------------------------- order

    protected override void OnColumnHeaderMouseClick(DataGridViewCellMouseEventArgs e)
    {
        base.OnColumnHeaderMouseClick(e);
        if (e.Button != MouseButtons.Left || e.ColumnIndex < 0) return;
        _ascending = _sorted != e.ColumnIndex || !_ascending;
        _sorted = e.ColumnIndex;
        SortRows();
    }

    void SortRows()
    {
        if (_sorted < 0 || Rows.Count < 2) return;
        var keys = Rows.Cast<DataGridViewRow>().ToDictionary(row => row, row => (row.Index, Key: SortKey(row.Cells[_sorted].Value as string)));
        Sort(new ByKey((left, right) =>
        {
            var (a, b) = (keys[left], keys[right]);
            // an empty cell stays below, whichever way the column is sorted
            if (a.Key.Kind != b.Key.Kind) return a.Key.Kind.CompareTo(b.Key.Kind);
            int order = a.Key.Number.CompareTo(b.Key.Number);
            if (order == 0) order = StringComparer.CurrentCultureIgnoreCase.Compare(a.Key.Text, b.Key.Text);
            return order == 0 ? a.Index.CompareTo(b.Index) : _ascending ? order : -order;
        }));
        foreach (DataGridViewColumn column in Columns)
            column.HeaderCell.SortGlyphDirection = column.Index != _sorted ? SortOrder.None
                : _ascending ? SortOrder.Ascending : SortOrder.Descending;
    }

    // money and dates by their amount, the rest by its letters
    static (int Kind, double Number, string Text) SortKey(string text)
    {
        if (string.IsNullOrEmpty(text) || text is "未確認" or "満了日不明") return (2, 0, "");
        if (text[0] == '£' && double.TryParse(text[1..], NumberStyles.Number, CultureInfo.InvariantCulture, out double money)) return (0, money, "");
        if (DateTime.TryParseExact(text.Split(' ')[0], "yyyy/M/d", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return (0, date.Ticks, text);
        return (1, 0, AppText.Out(text));
    }

    sealed class ByKey : System.Collections.IComparer
    {
        readonly Comparison<DataGridViewRow> _compare;
        internal ByKey(Comparison<DataGridViewRow> compare) => _compare = compare;
        public int Compare(object left, object right) => _compare((DataGridViewRow)left, (DataGridViewRow)right);
    }

    // ---------------------------------------------------------------- choice

    protected override void OnCellMouseDown(DataGridViewCellMouseEventArgs e)
    {
        if (e.RowIndex >= 0) _picked = true;
        base.OnCellMouseDown(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Up or Keys.Down or Keys.PageUp or Keys.PageDown or Keys.Home or Keys.End) _picked = true;
        base.OnKeyDown(e);
    }

    protected override bool ProcessDialogKey(Keys keys)
    {
        if (keys != (Keys.Control | Keys.Enter)) return base.ProcessDialogKey(keys);
        if (ChosenRow is { } row) Confirmed?.Invoke(row);
        return true;
    }

    protected override void OnSelectionChanged(EventArgs e)
    {
        // the control chooses its first row by itself: a button must never act on a player nobody picked
        if (!_picked && SelectedRows.Count > 0) { ClearSelection(); return; }
        base.OnSelectionChanged(e);
        if (!_filling) ChosenChanged?.Invoke();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if ((ModifierKeys & Keys.Shift) == 0) { base.OnMouseWheel(e); return; }
        if (HorizontalScrollBar.Visible)
            HorizontalScrollingOffset = Math.Clamp(HorizontalScrollingOffset - e.Delta, 0,
                Math.Max(0, HorizontalScrollBar.Maximum - HorizontalScrollBar.LargeChange + 1));
    }

    // ---------------------------------------------------------------- looks

    protected override void OnRowPrePaint(DataGridViewRowPrePaintEventArgs e)
    {
        base.OnRowPrePaint(e);
        e.PaintParts &= ~DataGridViewPaintParts.Focus;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_frozen > 0)
        {
            // where the columns that stay end
            int edge = Columns.Cast<DataGridViewColumn>().Where(column => column.Frozen).Sum(column => column.Width) - 1;
            using var line = new Pen(Theme.Line);
            e.Graphics.DrawLine(line, edge, 0, edge, ColumnHeadersHeight + Rows.GetRowsHeight(DataGridViewElementStates.Displayed));
        }
        // the corner between the two scroll bars is painted in the light system colour
        if (!HorizontalScrollBar.Visible || !VerticalScrollBar.Visible) return;
        using var corner = new SolidBrush(Theme.Surface);
        e.Graphics.FillRectangle(corner, VerticalScrollBar.Left, HorizontalScrollBar.Top, VerticalScrollBar.Width, HorizontalScrollBar.Height);
    }
}
