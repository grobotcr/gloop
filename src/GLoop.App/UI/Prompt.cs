namespace GLoop.App.UI;

/// <summary>Cuadro de diálogo simple para pedir un texto.</summary>
internal static class Prompt
{
    public static string? Show(string title, string label, string initial = "", IWin32Window? owner = null)
    {
        using var form = new Form
        {
            Text = title,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            MinimizeBox = false,
            MaximizeBox = false,
            ClientSize = new Size(380, 120),
            Font = SystemFonts.MessageBoxFont,
        };
        var text = new Label { Text = label, Left = 12, Top = 12, Width = 356, AutoSize = false, Height = 20 };
        var box = new TextBox { Text = initial, Left = 12, Top = 38, Width = 356 };
        var ok = new Button { Text = "Aceptar", DialogResult = DialogResult.OK, Left = 212, Top = 78, Width = 75 };
        var cancel = new Button { Text = "Cancelar", DialogResult = DialogResult.Cancel, Left = 293, Top = 78, Width = 75 };
        form.Controls.AddRange(new Control[] { text, box, ok, cancel });
        form.AcceptButton = ok;
        form.CancelButton = cancel;

        var result = owner is null ? form.ShowDialog() : form.ShowDialog(owner);
        return result == DialogResult.OK && !string.IsNullOrWhiteSpace(box.Text) ? box.Text.Trim() : null;
    }
}
