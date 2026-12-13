using GLoop.App.Midi;
using GLoop.Core.Mdns;
using GLoop.Core.RtpMidi;

namespace GLoop.App.UI;

/// <summary>Ventana principal: cables, sesiones de red y registro.</summary>
internal sealed class MainForm : Form
{
    private readonly AppController _app;

    private readonly ListView _cables = MakeList(("Nombre", 220), ("Estado", 160), ("Mensajes/s", 90));
    private readonly NumericUpDown _threshold = new() { Minimum = 200, Maximum = 100_000, Increment = 500, Width = 90 };

    private readonly ListView _sessions = MakeList(("Sesión", 170), ("Puerto", 60), ("Estado", 90),
        ("Conectados", 80), ("Entrada/s", 70), ("Salida/s", 70));
    private readonly ListView _participants = MakeList(("Equipo", 150), ("Dirección", 120), ("Latencia", 70));
    private readonly ListView _discovered = MakeList(("Equipo en la red", 170), ("Dirección", 140));
    private readonly CheckBox _autoReconnect = new() { Text = "Reconectar automáticamente", AutoSize = true };

    private readonly TextBox _log = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
        Font = new Font(FontFamily.GenericMonospace, 9f), BackColor = SystemColors.Window,
    };
    private int _logShown;

    public MainForm(AppController app)
    {
        _app = app;
        Text = "GLoop — cables MIDI virtuales y MIDI por red";
        Icon = IconFactory.Get(TrayLook.Active);
        ClientSize = new Size(760, 500);
        MinimumSize = new Size(640, 420);
        StartPosition = FormStartPosition.CenterScreen;
        Font = SystemFonts.MessageBoxFont;

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(BuildCablesTab());
        tabs.TabPages.Add(BuildNetworkTab());
        var logPage = new TabPage("Registro") { Padding = new Padding(8) };
        logPage.Controls.Add(_log);
        tabs.TabPages.Add(logPage);
        Controls.Add(tabs);

        RefreshData();
    }

    // ------------------------------------------------------------ pestaña Cables

    private TabPage BuildCablesTab()
    {
        var page = new TabPage("Cables virtuales") { Padding = new Padding(8) };

        var help = new Label
        {
            Dock = DockStyle.Top, Height = 40,
            Text = "Cada cable aparece como un puerto MIDI en todos tus programas. Lo que un programa envía " +
                   "por el cable lo reciben los demás que lo usen como entrada.",
        };

        var buttons = Buttons(
            ("Agregar…", () =>
            {
                var name = Prompt.Show("Nuevo cable", "Nombre del puerto MIDI:", $"GLoop Cable {_app.Cables.Count + 1}", this);
                if (name is not null) { _app.AddCable(name); RefreshData(); }
            }),
            ("Renombrar…", () =>
            {
                if (Selected(_cables) is not VirtualCable c) return;
                var name = Prompt.Show("Renombrar cable", "Nuevo nombre:", c.Config.Name, this);
                if (name is not null) { _app.RenameCable(c, name); RefreshData(); }
            }),
            ("Encender / apagar", () =>
            {
                if (Selected(_cables) is VirtualCable c) { _app.ToggleCable(c); RefreshData(); }
            }),
            ("Quitar", () =>
            {
                if (Selected(_cables) is not VirtualCable c) return;
                if (MessageBox.Show(this, $"¿Quitar el cable \"{c.Config.Name}\"?", "GLoop",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                { _app.RemoveCable(c); RefreshData(); }
            }));

        _threshold.Value = Math.Clamp(_app.Settings.LoopThreshold, 200, 100_000);
        _threshold.ValueChanged += (_, _) => { _app.Settings.LoopThreshold = (int)_threshold.Value; _app.Settings.Save(); };
        var thresholdRow = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 34, Padding = new Padding(0, 6, 0, 0) };
        thresholdRow.Controls.Add(new Label { Text = "Silenciar un cable si supera", AutoSize = true, Margin = new Padding(0, 6, 4, 0) });
        thresholdRow.Controls.Add(_threshold);
        thresholdRow.Controls.Add(new Label { Text = "mensajes por segundo (protección contra bucles)", AutoSize = true, Margin = new Padding(4, 6, 0, 0) });

        _cables.DoubleClick += (_, _) => { if (Selected(_cables) is VirtualCable c) { _app.ToggleCable(c); RefreshData(); } };

        page.Controls.Add(_cables);
        page.Controls.Add(buttons);
        page.Controls.Add(thresholdRow);
        page.Controls.Add(help);
        return page;
    }

    // ------------------------------------------------------------ pestaña Red

    private TabPage BuildNetworkTab()
    {
        var page = new TabPage("Red (RTP-MIDI)") { Padding = new Padding(8) };

        var help = new Label
        {
            Dock = DockStyle.Top, Height = 40,
            Text = "Cada sesión crea un puerto MIDI con su nombre y lo comparte por la red con Mac, iPad, " +
                   "rtpMIDI u otro PC con GLoop. Compatible con \"Configuración de Audio MIDI\" de macOS.",
        };

        var sessionButtons = Buttons(
            ("Nueva…", () =>
            {
                var name = Prompt.Show("Nueva sesión de red", "Nombre de la sesión:", Environment.MachineName, this);
                if (name is not null) { _app.AddBridge(name); RefreshData(); }
            }),
            ("Editar…", () =>
            {
                if (Selected(_sessions) is not NetworkBridge b) return;
                if (EditSession(b.Config.Name, b.Config.Port, b.Config.AcceptInvitations) is { } r)
                { _app.UpdateBridge(b, r.name, r.port, r.accept); RefreshData(); }
            }),
            ("Iniciar / detener", () =>
            {
                if (Selected(_sessions) is not NetworkBridge b) return;
                if (b.Running) _app.StopBridge(b); else _app.StartBridge(b);
                RefreshData();
            }),
            ("Quitar", () =>
            {
                if (Selected(_sessions) is not NetworkBridge b) return;
                if (MessageBox.Show(this, $"¿Quitar la sesión \"{b.Config.Name}\"?", "GLoop",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                { _app.RemoveBridge(b); RefreshData(); }
            }));

        _sessions.Height = 130;
        _sessions.Dock = DockStyle.Top;
        _sessions.SelectedIndexChanged += (_, _) => RefreshData();

        // Abajo: conectados (izq.) y equipos encontrados (der.)
        var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(0, 8, 0, 0) };
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

        var left = new GroupBox { Text = "Conectados a la sesión", Dock = DockStyle.Fill };
        left.Controls.Add(_participants);
        left.Controls.Add(Buttons(("Desconectar", () =>
        {
            if (Selected(_sessions) is NetworkBridge b && Selected(_participants) is RtpMidiParticipant p)
            { b.Disconnect(p); RefreshData(); }
        })));

        var right = new GroupBox { Text = "Equipos en la red", Dock = DockStyle.Fill };
        right.Controls.Add(_discovered);
        var rightButtons = Buttons(
            ("Conectar", () =>
            {
                if (Selected(_sessions) is not NetworkBridge b || Selected(_discovered) is not DiscoveredSession s) return;
                Connect(b, s.InstanceName);
            }),
            ("Por IP…", () =>
            {
                if (Selected(_sessions) is not NetworkBridge b) return;
                var target = Prompt.Show("Conectar", "Dirección (ej. 192.168.1.20:5004):", "", this);
                if (target is not null) Connect(b, target);
            }),
            ("Buscar", () => _app.Discovery?.Browse()));
        rightButtons.Controls.Add(_autoReconnect);
        right.Controls.Add(rightButtons);
        _discovered.DoubleClick += (_, _) =>
        {
            if (Selected(_sessions) is NetworkBridge b && Selected(_discovered) is DiscoveredSession s) Connect(b, s.InstanceName);
        };

        split.Controls.Add(left, 0, 0);
        split.Controls.Add(right, 1, 0);

        sessionButtons.Dock = DockStyle.Top;
        page.Controls.Add(split);
        page.Controls.Add(sessionButtons);
        page.Controls.Add(_sessions);
        page.Controls.Add(help);
        return page;
    }

    private void Connect(NetworkBridge bridge, string target)
    {
        if (!bridge.Running) _app.StartBridge(bridge);
        if (_autoReconnect.Checked && !bridge.Config.AutoConnect.Contains(target, StringComparer.OrdinalIgnoreCase))
        {
            bridge.Config.AutoConnect.Add(target);
            _app.Settings.Save();
        }
        _ = bridge.ConnectAsync(target);
    }

    private (string name, int port, bool accept)? EditSession(string name, int port, bool accept)
    {
        using var form = new Form
        {
            Text = "Editar sesión", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, ClientSize = new Size(360, 170), Font = Font,
        };
        var nameBox = new TextBox { Text = name, Left = 110, Top = 14, Width = 236 };
        var portBox = new NumericUpDown { Minimum = 1024, Maximum = 65534, Value = port, Left = 110, Top = 48, Width = 90 };
        var acceptBox = new CheckBox { Text = "Aceptar invitaciones de otros equipos", Checked = accept, Left = 110, Top = 82, AutoSize = true };
        var ok = new Button { Text = "Aceptar", DialogResult = DialogResult.OK, Left = 190, Top = 128, Width = 75 };
        var cancel = new Button { Text = "Cancelar", DialogResult = DialogResult.Cancel, Left = 271, Top = 128, Width = 75 };
        form.Controls.AddRange(new Control[]
        {
            new Label { Text = "Nombre:", Left = 14, Top = 17, AutoSize = true }, nameBox,
            new Label { Text = "Puerto UDP:", Left = 14, Top = 51, AutoSize = true }, portBox,
            new Label { Text = "(usa también el siguiente)", Left = 206, Top = 51, AutoSize = true, ForeColor = SystemColors.GrayText },
            acceptBox, ok, cancel,
        });
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        if (form.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(nameBox.Text)) return null;
        return (nameBox.Text.Trim(), (int)portBox.Value, acceptBox.Checked);
    }

    // ------------------------------------------------------------ actualización

    public void RefreshData()
    {
        if (IsDisposed) return;

        Sync(_cables, _app.Cables, c => new[]
        {
            c.Config.Name,
            c.State switch
            {
                CableState.On => "Encendido",
                CableState.Muted => "Silenciado (bucle)",
                CableState.Error => "Error",
                _ => "Apagado",
            },
            c.State == CableState.On ? $"{c.Rate:0}" : "",
        });

        Sync(_sessions, _app.Bridges, b => new[]
        {
            b.Config.Name, b.Config.Port.ToString(),
            b.Running ? "Activa" : b.Error is null ? "Detenida" : "Error",
            b.Participants.Count.ToString(),
            b.Running ? $"{b.InRate:0}" : "", b.Running ? $"{b.OutRate:0}" : "",
        });

        var bridge = Selected(_sessions) as NetworkBridge;
        Sync(_participants, bridge?.Participants.ToList() ?? new List<RtpMidiParticipant>(), p => new[]
        {
            p.Name, p.ControlEndPoint.Address.ToString(), $"{p.LatencyMs:0.0} ms",
        });

        var mine = _app.Bridges.Select(b => b.Config.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Sync(_discovered, (_app.Discovery?.Sessions ?? Array.Empty<DiscoveredSession>())
            .Where(s => !mine.Contains(s.InstanceName)).OrderBy(s => s.InstanceName).ToList(),
            s => new[] { s.InstanceName, s.EndPoint?.ToString() ?? "" });

        if (_app.LogLines.Count != _logShown)
        {
            _logShown = _app.LogLines.Count;
            _log.Text = string.Join(Environment.NewLine, _app.LogLines);
            _log.SelectionStart = _log.TextLength;
            _log.ScrollToCaret();
        }
    }

    /// <summary>Actualiza una lista sin perder la selección.</summary>
    private static void Sync<T>(ListView list, IReadOnlyList<T> items, Func<T, string[]> columns) where T : class
    {
        list.BeginUpdate();
        while (list.Items.Count > items.Count) list.Items.RemoveAt(list.Items.Count - 1);
        for (int i = 0; i < items.Count; i++)
        {
            var values = columns(items[i]);
            if (i >= list.Items.Count) list.Items.Add(new ListViewItem(values) { Tag = items[i] });
            else
            {
                var item = list.Items[i];
                item.Tag = items[i];
                for (int c = 0; c < values.Length; c++)
                {
                    if (c >= item.SubItems.Count) item.SubItems.Add(values[c]);
                    else if (item.SubItems[c].Text != values[c]) item.SubItems[c].Text = values[c];
                }
            }
        }
        if (list.SelectedItems.Count == 0 && list.Items.Count > 0 && list.MultiSelect == false)
            list.Items[0].Selected = true;
        list.EndUpdate();
    }

    private static object? Selected(ListView list) => list.SelectedItems.Count > 0 ? list.SelectedItems[0].Tag : null;

    private static ListView MakeList(params (string title, int width)[] columns)
    {
        var list = new ListView
        {
            View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false,
            Dock = DockStyle.Fill,
        };
        foreach (var (title, width) in columns) list.Columns.Add(title, width);
        return list;
    }

    private static FlowLayoutPanel Buttons(params (string text, Action action)[] buttons)
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
        foreach (var (text, action) in buttons)
        {
            var b = new Button { Text = text, AutoSize = true, MinimumSize = new Size(90, 28) };
            b.Click += (_, _) => action();
            panel.Controls.Add(b);
        }
        return panel;
    }
}
