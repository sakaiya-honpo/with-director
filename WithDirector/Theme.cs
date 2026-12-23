using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace WithDirector;

// The one place for the window's colours, letters and dark system parts (title bar, scroll bars).
internal static class Theme
{
    internal static readonly Icon AppIcon = new(typeof(Theme).Assembly.GetManifestResourceStream("icon.ico"));

    internal static readonly Color
        Back = Color.FromArgb(17, 19, 24),      // behind everything
        Surface = Color.FromArgb(25, 28, 35),   // lists, panes, the side bar
        Raised = Color.FromArgb(37, 41, 51),    // buttons, the chosen row, list headers
        Line = Color.FromArgb(50, 55, 67),
        Text = Color.FromArgb(234, 236, 242),
        Muted = Color.FromArgb(163, 170, 186),
        Good = Color.FromArgb(117, 211, 147), GoodFill = Color.FromArgb(31, 68, 48),
        Bad = Color.FromArgb(240, 138, 138), BadFill = Color.FromArgb(84, 39, 44),
        Need = Color.FromArgb(240, 190, 92),
        Brand = Color.FromArgb(214, 44, 66);

    // full-width kana (Yu Gothic UI squeezes them); part of Windows 11
    const string Wanted = "Noto Sans JP";
    static readonly string Family = FontFamily.Families.Any(family => family.Name == Wanted) ? Wanted : "Yu Gothic UI";
    internal static readonly Font Body = new(Family, 10f), Strong = new(Family, 10f, FontStyle.Bold),
        Small = new(Family, 9f), Heading = new(Family, 12f, FontStyle.Bold), Title = new(Family, 14f, FontStyle.Bold), Person = new(Family, 20f, FontStyle.Bold);

    internal static GraphicsPath Rounded(Rectangle box, int radius)
    {
        var path = new GraphicsPath();
        int d = Math.Min(radius * 2, Math.Min(box.Width, box.Height));
        path.AddArc(box.Left, box.Top, d, d, 180, 90);
        path.AddArc(box.Right - d, box.Top, d, d, 270, 90);
        path.AddArc(box.Right - d, box.Bottom - d, d, d, 0, 90);
        path.AddArc(box.Left, box.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // a label in a rounded box: filled when on, an outline when off
    internal static void Pill(Graphics g, Rectangle box, string text, Color ink, Color fill, Color line)
    {
        if (box.Width <= 4 || box.Height <= 4) return;
        var smoothing = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = Rounded(box, 5))
        {
            if (!fill.IsEmpty) { using var brush = new SolidBrush(fill); g.FillPath(brush, path); }
            if (!line.IsEmpty) { using var pen = new Pen(line); g.DrawPath(pen, path); }
        }
        g.SmoothingMode = smoothing;
        TextRenderer.DrawText(g, text, Small, box, ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
            | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding
            | TextFormatFlags.PreserveGraphicsClipping); // without it the words run over the columns that stay in place
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr window, string app, string ids);
    [DllImport("uxtheme.dll", EntryPoint = "#135")] static extern int SetPreferredAppMode(int mode);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    const int ForceDark = 2, DarkTitleBar = 20;

    // before the first window; the system's own dark scroll bars (looks only: a Windows without them keeps the light ones)
    internal static void UseDarkSystemParts()
    {
        try { SetPreferredAppMode(ForceDark); }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { }
    }

    internal static void Dark(Form form)
    {
        void TitleBar() { int on = 1; _ = DwmSetWindowAttribute(form.Handle, DarkTitleBar, ref on, sizeof(int)); }
        form.HandleCreated += (_, _) => TitleBar();
        if (form.IsHandleCreated) TitleBar();
        DarkParts(form);
    }

    static void DarkParts(Control parent)
    {
        foreach (Control control in parent.Controls)
        {
            if (control is TextBoxBase or ListBox or ListView or ScrollBar or ComboBox or UpDownBase)
            {
                string look = control is ComboBox ? "DarkMode_CFD" : "DarkMode_Explorer";
                control.HandleCreated += (_, _) => SetWindowTheme(control.Handle, look, null);
                if (control.IsHandleCreated) SetWindowTheme(control.Handle, look, null);
            }
            DarkParts(control);
        }
    }

    // a small question window in the same colours
    internal static void Skin(Form form)
    {
        form.Font = Body;
        form.BackColor = Surface;
        form.ForeColor = Text;
        foreach (Control control in form.Controls)
        {
            if (control is not Label) { control.BackColor = Raised; control.ForeColor = Text; }
            if (control is Button button) { button.FlatStyle = FlatStyle.Flat; button.FlatAppearance.BorderColor = Line; }
        }
        Dark(form);
        AppText.Watch(form);
    }
}

// an ordinary button whose words can still be read while it cannot be pressed
internal sealed class FlatDarkButton : Button
{
    protected override void OnPaint(PaintEventArgs e)
    {
        if (Enabled) { base.OnPaint(e); return; }
        e.Graphics.Clear(Theme.Surface);
        using (var line = new Pen(Theme.Line)) e.Graphics.DrawRectangle(line, 0, 0, Width - 1, Height - 1);
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Theme.Muted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }
}

// a button of the side bar: the open page has the brand's bar at its left
internal sealed class NavButton : Button
{
    bool _active, _over;
    internal bool Active { get => _active; set { _active = value; Invalidate(); } }

    internal NavButton(string text)
    {
        Text = text;
        Dock = DockStyle.Top;
        Height = 42;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnMouseEnter(EventArgs e) { _over = true; base.OnMouseEnter(e); Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { _over = false; base.OnMouseLeave(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(_active || _over ? Theme.Raised : Theme.Surface);
        if (_active) { using var bar = new SolidBrush(Theme.Brand); e.Graphics.FillRectangle(bar, 0, 0, 4, Height); }
        var box = new Rectangle(20, 0, Width - 24, Height);
        TextRenderer.DrawText(e.Graphics, Text, _active ? Theme.Strong : Theme.Body, box, _active || _over ? Theme.Text : Theme.Muted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -3, -3));
    }
}

// the window's language: both names stand in it, the one in use is filled
internal sealed class LanguageSwitch : Button
{
    internal LanguageSwitch()
    {
        AccessibleName = "表示言語の切り替え";
        Size = new Size(150, 34);
        Margin = new Padding(0, 0, 8, 0);
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        AppText.Renewed(this, Invalidate);
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        AppText.Choose(!AppText.English);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.Surface);
        using (var line = new Pen(Theme.Line)) e.Graphics.DrawRectangle(line, 0, 0, Width - 1, Height - 1);
        int half = Width / 2;
        Half(new Rectangle(3, 3, half - 4, Height - 7), "日本語", !AppText.English);
        Half(new Rectangle(half + 1, 3, half - 5, Height - 7), "English", AppText.English);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -2, -2));

        void Half(Rectangle box, string name, bool on)
            => Theme.Pill(e.Graphics, box, name, on ? Theme.Text : Theme.Muted, on ? Theme.Line : Color.Empty, Color.Empty);
    }
}

// an on/off switch; half on = only some of what it stands for is on
internal sealed class Toggle : CheckBox
{
    internal Toggle(string text)
    {
        Text = text;
        AutoSize = false;
        Dock = DockStyle.Top;
        Height = 32;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnCheckStateChanged(EventArgs e) { base.OnCheckStateChanged(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var track = new Rectangle(Width - 52, (Height - 18) / 2, 34, 18);
        using (var path = Theme.Rounded(track, 9))
        using (var fill = new SolidBrush(CheckState == CheckState.Unchecked ? Theme.Raised : Theme.GoodFill))
        using (var line = new Pen(CheckState == CheckState.Unchecked ? Theme.Line : Theme.Good))
        {
            g.FillPath(fill, path);
            g.DrawPath(line, path);
        }
        int x = CheckState switch { CheckState.Checked => track.Right - 15, CheckState.Indeterminate => track.Left + 11, _ => track.Left + 3 };
        using (var knob = new SolidBrush(CheckState == CheckState.Unchecked ? Theme.Muted : Theme.Good))
            g.FillEllipse(knob, x, track.Top + 3, 12, 12);
        TextRenderer.DrawText(g, Text, Theme.Small, new Rectangle(18, 0, track.Left - 22, Height), Theme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -3, -3));
    }
}
