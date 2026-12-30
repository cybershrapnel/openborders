using System.Drawing;
using System.Windows.Forms;

namespace OpenBorders.Ui;

/// <summary>
/// Shared dark palette + small control factories, so every window (hub,
/// settings, pairing dialogs) looks like one app instead of three eras.
/// The values match the app icon and the matrix hub window.
/// </summary>
internal static class Theme
{
    public static readonly Color Bg = Color.FromArgb(15, 23, 42);       // slate-900
    public static readonly Color Bar = Color.FromArgb(17, 24, 39);
    public static readonly Color Card = Color.FromArgb(30, 41, 59);     // slate-800
    public static readonly Color CardHi = Color.FromArgb(51, 65, 85);   // slate-700
    public static readonly Color Input = Color.FromArgb(2, 6, 23);      // slate-950
    public static readonly Color Edge = Color.FromArgb(51, 65, 85);
    public static readonly Color Fg = Color.FromArgb(226, 232, 240);    // slate-200
    public static readonly Color Dim = Color.FromArgb(148, 163, 184);   // slate-400
    public static readonly Color Hint = Color.FromArgb(100, 116, 139);  // slate-500
    public static readonly Color Accent = Color.FromArgb(56, 189, 248); // sky-400
    public static readonly Color Indigo = Color.FromArgb(129, 140, 248);
    public static readonly Color Green = Color.FromArgb(34, 197, 94);
    public static readonly Color Amber = Color.FromArgb(245, 158, 11);
    public static readonly Color Red = Color.FromArgb(239, 68, 68);
    public static readonly Color RedSoft = Color.FromArgb(248, 113, 113);

    /// <summary>Flat dark button matching the hub's action bar.</summary>
    public static Button FlatButton(string text, EventHandler? onClick = null)
    {
        Button b = new()
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = CardHi,
            ForeColor = Fg,
            FlatAppearance = { BorderSize = 0 },
            Cursor = Cursors.Hand,
            Height = 30,
            AutoEllipsis = true,
            TabStop = false,
            UseMnemonic = false,
        };
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(71, 85, 105);
        b.FlatAppearance.MouseDownBackColor = Card;
        if (onClick != null) b.Click += onClick;
        return b;
    }

    /// <summary>Primary (accent) button — the "do the thing" action.</summary>
    public static Button AccentButton(string text, EventHandler? onClick = null)
    {
        Button b = FlatButton(text, onClick);
        b.BackColor = Accent;
        b.ForeColor = Color.FromArgb(2, 6, 23);
        b.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(125, 211, 252);
        b.FlatAppearance.MouseDownBackColor = Color.FromArgb(14, 165, 233);
        return b;
    }

    /// <summary>Dark-mode TextBox (slate-950 fill, light text).</summary>
    public static TextBox DarkTextBox(bool password = false)
    {
        TextBox t = new()
        {
            BackColor = Input,
            ForeColor = Fg,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 9.5f),
        };
        if (password) t.UseSystemPasswordChar = true;
        return t;
    }

    /// <summary>Dark-mode NumericUpDown.</summary>
    public static NumericUpDown DarkNumeric(decimal min, decimal max, decimal value)
    {
        NumericUpDown n = new()
        {
            Minimum = min,
            Maximum = max,
            Value = Math.Clamp(value, min, max),
            BackColor = Input,
            ForeColor = Fg,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 9.5f),
        };
        return n;
    }

    public static Label SectionTitle(string text) => new()
    {
        Text = text,
        ForeColor = Accent,
        Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
        AutoSize = true,
        UseMnemonic = false,
    };

    public static Label FieldLabel(string text) => new()
    {
        Text = text,
        ForeColor = Dim,
        Font = new Font("Segoe UI", 9f),
        AutoSize = true,
        UseMnemonic = false,
    };

    public static Label HintLabel(string text) => new()
    {
        Text = text,
        ForeColor = Hint,
        Font = new Font("Segoe UI", 8.5f),
        AutoSize = false,
        UseMnemonic = false,
    };

    /// <summary>Slate-800 card panel.</summary>
    public static Panel CardPanel() => new()
    {
        BackColor = Card,
    };

    /// <summary>Shrink a form to fit the current monitor's working area and
    /// re-center it, so a tall settings page or wide hub never pushes its
    /// buttons off-screen on a small or heavily scaled display. No-op when it
    /// fits (the configured start position is kept).</summary>
    public static void ClampToWorkingArea(Form f)
    {
        try
        {
            Rectangle wa = Screen.FromControl(f).WorkingArea;
            Size want = f.Size;
            if (want.Width > wa.Width) want.Width = wa.Width;
            if (want.Height > wa.Height) want.Height = wa.Height;
            if (want == f.Size) return;
            f.Size = want; // MinimumSize (if any) still wins — WinForms clamps up
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(
                wa.X + Math.Max(0, (wa.Width - f.Width) / 2),
                wa.Y + Math.Max(0, (wa.Height - f.Height) / 2));
        }
        catch { /* never break a form over cosmetics */ }
    }
}