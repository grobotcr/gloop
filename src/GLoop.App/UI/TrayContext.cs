using GLoop.App.Midi;

namespace GLoop.App.UI;

/// <summary>Ícono en la bandeja de Windows con el menú rápido.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly AppController _app;
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly ContextMenuStrip _menu = new();
    private MainForm? _window;
    private Font _bold => _boldFont ??= new Font(_menu.Font, FontStyle.Bold);
    private Font? _boldFont;

    public TrayContext(AppController app)
    {
        _app = app;
        _tray = new NotifyIcon
        {
            Icon = IconFactory.Get(TrayLook.Idle),
            Text = "GLoop",
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _menu.Opening += (_, e) => { BuildMenu(); e.Cancel = false; };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };

        _app.LoopDetected += cable => _tray.ShowBalloonTip(5000, "Bucle MIDI detectado",
            $"\"{cable.Config.Name}\" se silenció para proteger tu PC. Corrige la ruta en tu programa y " +
            "vuelve a activarlo desde este ícono.", ToolTipIcon.Warning);
        _app.ErrorRaised += message => _tray.ShowBalloonTip(5000, "GLoop", message, ToolTipIcon.Error);

        _timer = new System.Windows.Forms.Timer { Interval = (int)(AppController.TickSeconds * 1000) };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();

        _app.StartAll();
        if (Environment.GetCommandLineArgs().Contains("--show")) ShowWindow();
    }

    private void OnTick()
    {
        _app.Tick();

        bool anyOn = _app.Cables.Any(c => c.State == CableState.On) || _app.Bridges.Any(b => b.Running);
        bool warning = _app.Cables.Any(c => c.State is CableState.Muted or CableState.Error);
        bool activity = _app.Cables.Any(c => c.HadActivity) || _app.Bridges.Any(b => b.InRate + b.OutRate > 0);

        _tray.Icon = IconFactory.Get(warning ? TrayLook.Warning
            : activity ? TrayLook.Activity
            : anyOn ? TrayLook.Active : TrayLook.Idle);

        int cables = _app.Cables.Count(c => c.State == CableState.On);
        int peers = _app.Bridges.Sum(b => b.Participants.Count);
        var text = $"GLoop — {cables} cable(s), {peers} equipo(s) en red";
        _tray.Text = text.Length > 63 ? text[..63] : text;

        _window?.RefreshData();
    }

    private void BuildMenu()
    {
        _menu.Items.Clear();
        _menu.Items.Add(new ToolStripLabel("Cables virtuales") { Font = _bold });

        foreach (var cable in _app.Cables)
        {
            string suffix = cable.State switch
            {
                CableState.Muted => "  (silenciado por bucle)",
                CableState.Error => "  (error)",
                _ => "",
            };
            var item = new ToolStripMenuItem(cable.Config.Name + suffix)
            {
                Checked = cable.State == CableState.On,
                ToolTipText = cable.Error ?? "Clic para encender o apagar",
            };
            var c = cable;
            item.Click += (_, _) => _app.ToggleCable(c);
            _menu.Items.Add(item);
        }
        _menu.Items.Add("Agregar cable…", null, (_, _) =>
        {
            var name = Prompt.Show("Nuevo cable", "Nombre del puerto MIDI:", $"GLoop Cable {_app.Cables.Count + 1}");
            if (name is not null) _app.AddCable(name);
        });

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripLabel("Red (RTP-MIDI)") { Font = _bold });

        foreach (var bridge in _app.Bridges)
        {
            var b = bridge;
            var sub = new ToolStripMenuItem($"{b.Config.Name}  ({b.Participants.Count} conectado(s))")
            {
                Checked = b.Running,
            };
            sub.DropDownItems.Add(new ToolStripMenuItem(b.Running ? "Detener sesión" : "Iniciar sesión", null,
                (_, _) => { if (b.Running) _app.StopBridge(b); else _app.StartBridge(b); }));

            if (b.Running)
            {
                sub.DropDownItems.Add(new ToolStripSeparator());
                foreach (var p in b.Participants)
                {
                    var pp = p;
                    sub.DropDownItems.Add(new ToolStripMenuItem($"Desconectar {p.Name} ({p.LatencyMs:0.0} ms)", null,
                        (_, _) => b.Disconnect(pp)));
                }

                var connect = new ToolStripMenuItem("Conectar a");
                var mine = _app.Bridges.Select(x => x.Config.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var found in _app.Discovery?.Sessions ?? Array.Empty<GLoop.Core.Mdns.DiscoveredSession>())
                {
                    if (mine.Contains(found.InstanceName)) continue;
                    var f = found;
                    connect.DropDownItems.Add(f.InstanceName, null, (_, _) => _ = b.ConnectAsync(f.InstanceName));
                }
                if (connect.DropDownItems.Count == 0)
                    connect.DropDownItems.Add(new ToolStripMenuItem("(no se encontraron equipos)") { Enabled = false });
                connect.DropDownItems.Add(new ToolStripSeparator());
                connect.DropDownItems.Add("Otra dirección (IP:puerto)…", null, (_, _) =>
                {
                    var target = Prompt.Show("Conectar", "Dirección del equipo (ej. 192.168.1.20:5004):");
                    if (target is not null) _ = b.ConnectAsync(target);
                });
                sub.DropDownItems.Add(connect);
            }
            _menu.Items.Add(sub);
        }
        _menu.Items.Add("Nueva sesión de red…", null, (_, _) =>
        {
            var name = Prompt.Show("Nueva sesión de red", "Nombre de la sesión (así la verán otros equipos):",
                _app.Bridges.Count == 0 ? Environment.MachineName : $"{Environment.MachineName} {_app.Bridges.Count + 1}");
            if (name is not null) _app.AddBridge(name);
        });

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Abrir GLoop…", null, (_, _) => ShowWindow());
        var autostart = new ToolStripMenuItem("Iniciar con Windows") { Checked = AppSettings.StartWithWindows };
        autostart.Click += (_, _) => AppSettings.StartWithWindows = !AppSettings.StartWithWindows;
        _menu.Items.Add(autostart);
        _menu.Items.Add("Salir", null, (_, _) => ExitThread());
    }

    private void ShowWindow()
    {
        if (_window is null || _window.IsDisposed)
        {
            _window = new MainForm(_app);
            _window.FormClosed += (_, _) => _window = null;
        }
        _window.Show();
        _window.WindowState = FormWindowState.Normal;
        _window.Activate();
    }

    protected override void ExitThreadCore()
    {
        _timer.Stop();
        _window?.Close();
        _tray.Visible = false;
        _tray.Dispose();
        _app.Dispose();
        base.ExitThreadCore();
    }
}
