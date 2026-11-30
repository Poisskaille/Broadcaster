using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Broadcaster
{
    // Only the settings window is styled; the capture renderer is never involved.
    internal sealed class OptionsThemeStyler
    {
        private sealed class Original
        {
            public Color Back, Fore;
            public FlatStyle Flat;
            public bool Visual, PageVisual;
            public Color Border, Hover, Down, Checked;
            public int BorderSize;
            public DrawMode ComboDraw;
            public TabDrawMode TabDraw;
            public FlatStyle GroupFlat;
        }

        private readonly Dictionary<Control, Original> _original = new Dictionary<Control, Original>();
        private Color _window, _surface, _input, _text, _muted, _border, _accent, _hover;
        private bool _dark;
        private bool _custom;
        private bool _xp;
        private sealed class ButtonState { public bool Hover, Pressed; }
        private readonly Dictionary<ButtonBase, ButtonState> _buttons = new Dictionary<ButtonBase, ButtonState>();
        private readonly Dictionary<Control, ChromeHook> _hooks = new Dictionary<Control, ChromeHook>();
        internal static readonly string[] ThemeIds = { "Light", "Dark", "Broadcaster", "Graphite", "Navy", "Slate", "Sand", "Forest", "XP" };


        internal static string Normalize(string value)
        {
            foreach (string id in ThemeIds)
                if (string.Equals(value, id, StringComparison.OrdinalIgnoreCase)) return id;
            return "Light";
        }

        internal void Apply(Form form, string theme)
        {
            theme = Normalize(theme);
            // Keep the user's accessibility palette when high contrast is enabled.
            _custom = theme != "Light" && !SystemInformation.HighContrast;
            _xp = _custom && theme == "XP";
            _dark = _custom && theme != "Slate" && theme != "Sand" && !_xp;
            switch (theme)
            {
                case "XP": Palette(0xECE9D8, 0xF5F3EA, 0xFFFFFF, 0x183152, 0x706D62, 0x003C74, 0x215DC6, 0xE2EFFF); break;
                case "Broadcaster": Palette(0x1F2328, 0x292F36, 0x39424C, 0xE3EAF1, 0xADB8C5, 0x555C66, 0x6CCDF1, 0x485562); break;
                case "Graphite": Palette(0x151515, 0x1D1D1D, 0x292929, 0xF0F0F0, 0xB0B0B0, 0x555555, 0xD0D0D0, 0x393939); break;
                case "Navy": Palette(0x192331, 0x222F40, 0x304157, 0xEDF2F8, 0xB8C6D8, 0x52667F, 0x9CC5FF, 0x405572); break;
                case "Slate": Palette(0xDCE2E8, 0xE9EDF1, 0xF3F5F7, 0x253445, 0x516070, 0x9AA8B7, 0x285A89, 0xCCD8E4); break;
                case "Sand": Palette(0xE5DED2, 0xF0EAE0, 0xF8F3EB, 0x392F26, 0x6D5E50, 0xB5A596, 0x80552F, 0xDFD0BD); break;
                case "Forest": Palette(0x202923, 0x29372E, 0x394A3E, 0xE8F0E9, 0xB6C7BA, 0x586F5F, 0xA1D4AA, 0x485E4D); break;
                default: Palette(0x202020, 0x292929, 0x383838, 0xEEEEEE, 0xB4B4B4, 0x505050, 0xAAAAAA, 0x444444); break;
            }
            form.SuspendLayout();
            try
            {
                RememberTree(form);
                StyleTree(form);
                if (form.IsHandleCreated) TryTitleBar(form.Handle, _dark, _xp);
            }
            finally { form.ResumeLayout(true); }
            form.Invalidate(true);
        }

        private void RememberTree(Control c)
        {
            if (!_original.ContainsKey(c))
            {
                var original = new Original { Back = c.BackColor, Fore = c.ForeColor };
                if (c is ButtonBase button)
                {
                    original.Flat = button.FlatStyle;
                    original.Visual = button.UseVisualStyleBackColor;
                    original.Border = button.FlatAppearance.BorderColor;
                    original.BorderSize = button.FlatAppearance.BorderSize;
                    original.Hover = button.FlatAppearance.MouseOverBackColor;
                    original.Down = button.FlatAppearance.MouseDownBackColor;
                    original.Checked = button.FlatAppearance.CheckedBackColor;
                    if (IsFullButton(button)) RememberButton(button);
                }
                if (c is ComboBox combo)
                {
                    original.Flat = combo.FlatStyle;
                    original.ComboDraw = combo.DrawMode;
                    combo.DrawItem += DrawCombo;
                }
                if (c is TabControl tabs)
                {
                    original.TabDraw = tabs.DrawMode;
                    tabs.DrawItem += DrawTab;
                }
                if (c is GroupBox group) { original.GroupFlat = group.FlatStyle; group.Paint += DrawGroup; }
                if (c is TabControl || c is ComboBox || c is NumericUpDown || c is TextBoxBase || c is TrackBar)
                    _hooks.Add(c, new ChromeHook(c, this));
                if (c is TabPage page) original.PageVisual = page.UseVisualStyleBackColor;
                _original.Add(c, original);
            }
            foreach (Control child in c.Controls) RememberTree(child);
        }

        private void StyleTree(Control c)
        {
            Original o = _original[c];
            // Preserve the actual background-image preview.
            if (!(c is PictureBox))
            {
                if (!_custom)
                {
                    c.BackColor = o.Back;
                    c.ForeColor = o.Fore;
                }
                else
                {
                    Color parent = c.Parent == null ? _window : c.Parent.BackColor;
                    c.BackColor = c is Form || c is TabControl ? _window :
                        c is TabPage || c is GroupBox ? _surface :
                        c is TextBoxBase || c is NumericUpDown || c is ComboBox ? _input : parent;
                    c.ForeColor = o.Fore.ToArgb() == Color.DarkRed.ToArgb() ? (_dark ? Color.FromArgb(255,135,135) : Color.DarkRed) :
                        o.Fore.ToArgb() == Color.DimGray.ToArgb() || o.Fore.ToArgb() == Color.Gray.ToArgb() ? _muted : _text;
                }
            }
            if (c is GroupBox group) group.FlatStyle = _custom ? FlatStyle.Flat : o.GroupFlat;
            if (c is TabPage page) page.UseVisualStyleBackColor = !_custom && o.PageVisual;
            if (c is TabControl tabs) tabs.DrawMode = _custom ? TabDrawMode.OwnerDrawFixed : o.TabDraw;
            if (c is ComboBox combo)
            {
                combo.FlatStyle = _custom ? FlatStyle.Flat : o.Flat;
                combo.DrawMode = _custom ? DrawMode.OwnerDrawFixed : o.ComboDraw;
            }
            if (c is ButtonBase button)
            {
                button.FlatStyle = _custom ? FlatStyle.Flat : o.Flat;
                button.UseVisualStyleBackColor = !_custom && o.Visual;
                bool fullButton = IsFullButton(button);
                if (_custom && fullButton) button.BackColor = _input;
                button.FlatAppearance.BorderColor = _custom ? _border : o.Border;
                button.FlatAppearance.BorderSize = _custom && fullButton ? 0 : o.BorderSize;
                button.FlatAppearance.MouseOverBackColor = _custom ? _hover : o.Hover;
                button.FlatAppearance.MouseDownBackColor = _custom ? _border : o.Down;
                button.FlatAppearance.CheckedBackColor = _custom ? _hover : o.Checked;
                if (_custom && fullButton && button == (c.FindForm() as Form)?.AcceptButton)
                {
                    button.FlatAppearance.BorderColor = _accent;
                    button.ForeColor = _accent;
                }
            }
            if (_hooks.ContainsKey(c) || c is ButtonBase b && IsFullButton(b)) ApplyNativeTheme(c);
            foreach (Control child in c.Controls) StyleTree(child);
        }

        private static bool IsFullButton(ButtonBase button) => button is Button ||
            (button is CheckBox cb && cb.Appearance == Appearance.Button) ||
            (button is RadioButton rb && rb.Appearance == Appearance.Button);

        private void RememberButton(ButtonBase button)
        {
            var state = new ButtonState();
            _buttons.Add(button, state);
            button.Paint += DrawButton;
            button.MouseEnter += (s, e) => { state.Hover = true; button.Invalidate(); };
            button.MouseLeave += (s, e) => { state.Hover = false; button.Invalidate(); };
            button.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) state.Pressed = true; button.Invalidate(); };
            button.MouseUp += (s, e) => { state.Pressed = false; button.Invalidate(); };
            button.MouseCaptureChanged += (s, e) => { if (!button.Capture) state.Pressed = false; button.Invalidate(); };
            button.KeyDown += (s, e) => { if (e.KeyCode == Keys.Space) { state.Pressed = true; button.Invalidate(); } };
            button.KeyUp += (s, e) => { if (e.KeyCode == Keys.Space) { state.Pressed = false; button.Invalidate(); } };
            button.GotFocus += (s, e) => button.Invalidate();
            button.LostFocus += (s, e) => { state.Pressed = false; button.Invalidate(); };
            button.EnabledChanged += (s, e) => { state.Pressed = false; button.Invalidate(); };
            button.HandleCreated += (s, e) => ApplyNativeTheme(button);
            if (button is CheckBox cb) cb.CheckedChanged += (s, e) => button.Invalidate();
            if (button is RadioButton rb) rb.CheckedChanged += (s, e) => button.Invalidate();
        }

        private void DrawButton(object sender, PaintEventArgs e)
        {
            if (!_custom || !(sender is ButtonBase button) || !_buttons.TryGetValue(button, out var state)) return;
            var r = button.ClientRectangle;
            if (r.Width < 4 || r.Height < 4) return;
            bool enabled = button.Enabled;
            bool pressed = enabled && state.Pressed && (state.Hover || button.Focused);
            bool hover = enabled && state.Hover;
            bool selected = (button is CheckBox cb && cb.Checked) || (button is RadioButton rb && rb.Checked);
            bool primary = button == button.FindForm()?.AcceptButton;
            Color face = !enabled ? _surface : pressed ? _border : hover || selected ? _hover : _input;
            Color edge = enabled && (primary || hover || selected || button.Focused) ? _accent : _border;
            Color ink = !enabled ? _muted : primary && !_xp && !pressed ? _accent : _text;
            if (pressed && !_dark) { face = _hover; ink = _text; }
            // Repaint every pixel, including the default WinForms focus/default-button ring.
            using (var clear = new SolidBrush(button.Parent?.BackColor ?? _window)) e.Graphics.FillRectangle(clear, r);
            var oldSmoothing = e.Graphics.SmoothingMode;
            if (_xp)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var shape = RoundedButton(r, 4))
                using (var fill = new LinearGradientBrush(r,
                    !enabled ? Rgb(0xF5F4EE) : pressed ? Rgb(0xD5E4F6) : Color.White,
                    !enabled ? Rgb(0xDFDCD0) : pressed ? Rgb(0xF1F6FC) : Rgb(0xD6E4F2), 90f))
                using (var pen = new Pen(enabled ? Rgb(0x003C74) : Rgb(0xACA899)))
                {
                    e.Graphics.FillPath(fill, shape);
                    e.Graphics.DrawPath(pen, shape);
                }
                if (enabled && (hover || primary || selected))
                {
                    using (var highlight = new Pen(hover ? Rgb(0xF7A437) : Rgb(0x84A9EA), 2))
                        e.Graphics.DrawLine(highlight, 4, r.Top + 2, r.Right - 5, r.Top + 2);
                }
            }
            else
            {
                using (var fill = new SolidBrush(face)) e.Graphics.FillRectangle(fill, r);
                using (var pen = new Pen(edge)) e.Graphics.DrawRectangle(pen, 0, 0, r.Width - 1, r.Height - 1);
            }
            e.Graphics.SmoothingMode = oldSmoothing;
            var textBounds = Rectangle.FromLTRB(4 + button.Padding.Left, 2 + button.Padding.Top,
                Math.Max(5 + button.Padding.Left, r.Right - 4 - button.Padding.Right),
                Math.Max(3 + button.Padding.Top, r.Bottom - 2 - button.Padding.Bottom));
            TextFormatFlags flags = TextFormatFlags.EndEllipsis | TextFormatFlags.WordBreak;
            switch (button.TextAlign)
            {
                case ContentAlignment.TopLeft: case ContentAlignment.MiddleLeft: case ContentAlignment.BottomLeft: flags |= TextFormatFlags.Left; break;
                case ContentAlignment.TopRight: case ContentAlignment.MiddleRight: case ContentAlignment.BottomRight: flags |= TextFormatFlags.Right; break;
                default: flags |= TextFormatFlags.HorizontalCenter; break;
            }
            switch (button.TextAlign)
            {
                case ContentAlignment.TopLeft: case ContentAlignment.TopCenter: case ContentAlignment.TopRight: flags |= TextFormatFlags.Top; break;
                case ContentAlignment.BottomLeft: case ContentAlignment.BottomCenter: case ContentAlignment.BottomRight: flags |= TextFormatFlags.Bottom; break;
                default: flags |= TextFormatFlags.VerticalCenter; break;
            }
            if (!button.UseMnemonic) flags |= TextFormatFlags.NoPrefix;
            if (button.RightToLeft == RightToLeft.Yes) flags |= TextFormatFlags.RightToLeft;
            TextRenderer.DrawText(e.Graphics, button.Text, button.Font, textBounds, ink, flags);
            if (enabled && button.Focused && r.Width > 10 && r.Height > 10)
                using (var focus = new Pen(_accent) { DashStyle = DashStyle.Dot })
                    e.Graphics.DrawRectangle(focus, 3, 3, r.Width - 7, r.Height - 7);
        }

        private static GraphicsPath RoundedButton(Rectangle bounds, int radius)
        {
            var r = Rectangle.Inflate(bounds, -1, -1);
            int d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            var path = new GraphicsPath();
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private void DrawCombo(object sender, DrawItemEventArgs e)
        {
            if (!_custom) return;
            var combo = (ComboBox)sender;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            bool disabled = !combo.Enabled || (e.State & DrawItemState.Disabled) != 0;
            using (var brush = new SolidBrush(selected ? _hover : _input)) e.Graphics.FillRectangle(brush, e.Bounds);
            string value = e.Index >= 0 && e.Index < combo.Items.Count ? combo.GetItemText(combo.Items[e.Index]) : combo.Text;
            var r = Rectangle.Inflate(e.Bounds, -3, 0);
            TextRenderer.DrawText(e.Graphics, value, combo.Font, r, disabled ? _muted : _text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if ((e.State & DrawItemState.Focus) != 0) ControlPaint.DrawFocusRectangle(e.Graphics, e.Bounds, _accent, _hover);
        }

        private void DrawTab(object sender, DrawItemEventArgs e)
        {
            if (!_custom) return;
            var tabs = (TabControl)sender;
            if (e.Index < 0 || e.Index >= tabs.TabPages.Count) return;
            bool selected = e.Index == tabs.SelectedIndex;
            Rectangle r = e.Bounds;
            using (var brush = new SolidBrush(selected ? _surface : _window)) e.Graphics.FillRectangle(brush, r);
            TextRenderer.DrawText(e.Graphics, tabs.TabPages[e.Index].Text, tabs.Font, r,
                selected ? _accent : _text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            if (selected)
            {
                using (var brush = new SolidBrush(_accent)) e.Graphics.FillRectangle(brush, r.Left + 2, r.Bottom - 3, Math.Max(1, r.Width - 4), 2);
            }
            if (selected && tabs.Focused) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(r, -3, -4), _accent, _surface);
        }

        private static Color Rgb(int rgb) => Color.FromArgb((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
        private void Palette(int window, int surface, int input, int text, int muted, int border, int accent, int hover)
        {
            _window = Rgb(window); _surface = Rgb(surface); _input = Rgb(input); _text = Rgb(text);
            _muted = Rgb(muted); _border = Rgb(border); _accent = Rgb(accent); _hover = Rgb(hover);
        }

        private void DrawGroup(object sender, PaintEventArgs e)
        {
            if (!_custom) return;
            var group = (GroupBox)sender;
            var r = group.ClientRectangle;
            int top = group.Font.Height / 2;
            if (r.Width < 3 || r.Height <= top + 2) return;
            using (var fill = new SolidBrush(group.BackColor)) e.Graphics.FillRectangle(fill, r);
            using (var pen = new Pen(_border)) e.Graphics.DrawRectangle(pen, 0, top, r.Width - 1, r.Height - top - 1);
            var label = new Rectangle(8, 0, Math.Max(0, r.Width - 16), group.Font.Height + 2);
            int width = Math.Min(label.Width, TextRenderer.MeasureText(group.Text, group.Font).Width + 4);
            using (var fill = new SolidBrush(group.BackColor)) e.Graphics.FillRectangle(fill, label.X, 0, width, label.Height);
            TextRenderer.DrawText(e.Graphics, group.Text, group.Font, label, group.Enabled ? _text : _muted,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string app, string id);

        private void ApplyNativeTheme(Control c)
        {
            if (!c.IsHandleCreated) return;
            try
            {
                // Disable the light visual-style frame for custom tabs; use dark native
                // scrollbars/spinners where Windows supports that theme class.
                string app = !_custom ? null : c is TabControl || c is ButtonBase ? "" : _dark ? "DarkMode_Explorer" : null;
                SetWindowTheme(c.Handle, app, app == "" ? "" : null);
                if (c is NumericUpDown)
                    foreach (Control child in c.Controls)
                        if (child.IsHandleCreated) SetWindowTheme(child.Handle, app, null);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        private sealed class ChromeHook : NativeWindow
        {
            private readonly Control _control;
            private readonly OptionsThemeStyler _owner;
            internal ChromeHook(Control control, OptionsThemeStyler owner)
            {
                _control = control; _owner = owner;
                control.HandleCreated += (s, e) => { AssignHandle(control.Handle); owner.ApplyNativeTheme(control); };
                control.HandleDestroyed += (s, e) => ReleaseHandle();
                if (control.IsHandleCreated) AssignHandle(control.Handle);
            }
            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (m.Msg != 0x000F || !_owner._custom || !_control.IsHandleCreated || !_control.Visible) return;
                if (!(_control is TabControl) && !(_control is ComboBox)) return;
                using (var g = Graphics.FromHwnd(_control.Handle))
                using (var border = new Pen(_owner._border))
                {
                    var r = _control.ClientRectangle;
                    if (r.Width < 4 || r.Height < 4) return;
                    if (_control is TabControl tabs)
                    {
                        // Paint only native chrome, never the page or owner-drawn headers.
                        using (var region = new Region(r))
                        using (var fill = new SolidBrush(_owner._window))
                        {
                            region.Exclude(tabs.DisplayRectangle);
                            for (int i = 0; i < tabs.TabCount; i++) region.Exclude(tabs.GetTabRect(i));
                            g.FillRegion(fill, region);
                        }
                        var page = Rectangle.Inflate(tabs.DisplayRectangle, 1, 1);
                        if (page.Width > 0 && page.Height > 0) g.DrawRectangle(border, page.X, page.Y, page.Width - 1, page.Height - 1);
                    }
                    else if (_control is ComboBox combo && combo.DropDownStyle != ComboBoxStyle.Simple)
                    {
                        int w = Math.Min(r.Width - 4, SystemInformation.VerticalScrollBarWidth + 3);
                        int x = combo.RightToLeft == RightToLeft.Yes ? 1 : r.Right - w - 1;
                        var arrow = new Rectangle(x, 1, w, r.Height - 2);
                        using (var fill = new SolidBrush(_owner._input)) g.FillRectangle(fill, arrow);
                        int cx = arrow.Left + arrow.Width / 2, cy = arrow.Top + arrow.Height / 2;
                        using (var fill = new SolidBrush(combo.Enabled ? _owner._text : _owner._muted))
                            g.FillPolygon(fill, new[] { new Point(cx - 4, cy - 2), new Point(cx + 4, cy - 2), new Point(cx, cy + 3) });
                        g.DrawRectangle(border, 0, 0, r.Width - 1, r.Height - 1);
                    }
                }
            }
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        private static void TryTitleBar(IntPtr hwnd, bool dark, bool xp)
        {
            int value = dark ? 1 : 0;
            try
            {
                if (DwmSetWindowAttribute(hwnd, 20, ref value, sizeof(int)) != 0)
                    DwmSetWindowAttribute(hwnd, 19, ref value, sizeof(int));
                // Windows 11 supports caption colors; older versions safely ignore them.
                int caption = xp ? 0x00C65D21 : -1;
                int text = xp ? 0x00FFFFFF : -1;
                DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
                DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }
    }
}
