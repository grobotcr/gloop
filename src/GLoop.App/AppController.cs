using System.Collections.Concurrent;
using GLoop.App.Midi;
using GLoop.Core.Mdns;

namespace GLoop.App;

/// <summary>Lógica de la app: cables, sesiones de red, Bonjour y detección de bucles.</summary>
internal sealed class AppController : IDisposable
{
    public const double TickSeconds = 0.25;

    private readonly IMidiBackend _backend;
    private readonly Dictionary<VirtualCable, int> _overThreshold = new();
    private readonly ConcurrentQueue<string> _pendingLog = new();

    public AppController(AppSettings settings, IMidiBackend backend)
    {
        Settings = settings;
        _backend = backend;
        Log($"Puertos MIDI con: {backend.DisplayName}");

        if (settings.BonjourEnabled)
        {
            Discovery = new AppleMidiDiscovery();
            Discovery.Log += Log;
            if (!Discovery.Start())
            {
                Log("Bonjour no se pudo iniciar: podrás conectar por IP, pero no se verán los equipos automáticamente.");
                Discovery.Dispose();
                Discovery = null;
            }
        }

        foreach (var c in settings.Cables) Cables.Add(new VirtualCable(_backend, c));
        foreach (var n in settings.NetworkSessions) Bridges.Add(new NetworkBridge(_backend, n, Discovery, Log));
    }

    public AppSettings Settings { get; }
    public AppleMidiDiscovery? Discovery { get; }
    public List<VirtualCable> Cables { get; } = new();
    public List<NetworkBridge> Bridges { get; } = new();
    public List<string> LogLines { get; } = new();

    public event Action<VirtualCable>? LoopDetected;
    public event Action<string>? ErrorRaised;

    public void StartAll()
    {
        foreach (var c in Cables.Where(c => c.Config.Enabled)) EnableCable(c);
        foreach (var b in Bridges.Where(b => b.Config.Enabled)) StartBridge(b);
        Settings.Save();
    }

    public void Log(string line) => _pendingLog.Enqueue($"{DateTime.Now:HH:mm:ss}  {line}");

    // ------------------------------------------------------------ cables

    public void EnableCable(VirtualCable cable)
    {
        cable.Config.Enabled = true;
        if (cable.Enable()) Log($"Cable \"{cable.Config.Name}\" activo");
        else if (cable.Error is not null) { Log(cable.Error); ErrorRaised?.Invoke(cable.Error); }
        Settings.Save();
    }

    public void DisableCable(VirtualCable cable)
    {
        cable.Config.Enabled = false;
        cable.Disable();
        Log($"Cable \"{cable.Config.Name}\" apagado");
        Settings.Save();
    }

    public void ToggleCable(VirtualCable cable)
    {
        if (cable.State == CableState.On) DisableCable(cable);
        else EnableCable(cable);
    }

    public VirtualCable AddCable(string name)
    {
        var config = new CableConfig { Name = name };
        Settings.Cables.Add(config);
        var cable = new VirtualCable(_backend, config);
        Cables.Add(cable);
        EnableCable(cable);
        return cable;
    }

    public void RenameCable(VirtualCable cable, string name)
    {
        bool wasOn = cable.State == CableState.On;
        cable.Disable();
        cable.Config.Name = name;
        if (wasOn) cable.Enable();
        Settings.Save();
    }

    public void RemoveCable(VirtualCable cable)
    {
        cable.Dispose();
        Cables.Remove(cable);
        Settings.Cables.Remove(cable.Config);
        Settings.Save();
    }

    // ------------------------------------------------------------ sesiones de red

    public void StartBridge(NetworkBridge bridge)
    {
        bridge.Config.Enabled = true;
        if (!bridge.Start() && bridge.Error is not null)
        {
            Log(bridge.Error);
            ErrorRaised?.Invoke(bridge.Error);
        }
        Settings.Save();
    }

    public void StopBridge(NetworkBridge bridge)
    {
        bridge.Config.Enabled = false;
        bridge.Stop();
        Log($"Sesión \"{bridge.Config.Name}\" detenida");
        Settings.Save();
    }

    public NetworkBridge AddBridge(string name)
    {
        // Primer par de puertos libre (rtpMIDI u otra app puede estar usando el 5004).
        int port = 5004;
        while (Settings.NetworkSessions.Any(s => Math.Abs(s.Port - port) < 2) || !UdpPairFree(port)) port += 2;
        var config = new NetworkSessionConfig { Name = name, Port = port };
        Settings.NetworkSessions.Add(config);
        var bridge = new NetworkBridge(_backend, config, Discovery, Log);
        Bridges.Add(bridge);
        StartBridge(bridge);
        return bridge;
    }

    private static bool UdpPairFree(int port)
    {
        try
        {
            using var a = new System.Net.Sockets.UdpClient(port);
            using var b = new System.Net.Sockets.UdpClient(port + 1);
            return true;
        }
        catch (System.Net.Sockets.SocketException) { return false; }
    }

    public void RemoveBridge(NetworkBridge bridge)
    {
        bridge.Dispose();
        Bridges.Remove(bridge);
        Settings.NetworkSessions.Remove(bridge.Config);
        Settings.Save();
    }

    public void UpdateBridge(NetworkBridge bridge, string name, int port, bool acceptInvitations)
    {
        bool wasRunning = bridge.Running;
        bridge.Stop();
        bridge.Config.Name = name;
        bridge.Config.Port = port;
        bridge.Config.AcceptInvitations = acceptInvitations;
        if (wasRunning) StartBridge(bridge);
        Settings.Save();
    }

    // ------------------------------------------------------------ ciclo

    /// <summary>Se llama cada <see cref="TickSeconds"/> desde el hilo de la interfaz.</summary>
    public void Tick()
    {
        while (_pendingLog.TryDequeue(out var line))
        {
            LogLines.Add(line);
            if (LogLines.Count > 500) LogLines.RemoveAt(0);
        }

        foreach (var cable in Cables)
        {
            cable.Tick(TickSeconds);
            if (cable.State != CableState.On) continue;

            int over = cable.Rate > Settings.LoopThreshold ? _overThreshold.GetValueOrDefault(cable) + 1 : 0;
            _overThreshold[cable] = over;
            if (over >= 2) // medio segundo seguido por encima del límite
            {
                _overThreshold[cable] = 0;
                cable.Disable(muted: true);
                Log($"¡Bucle MIDI en \"{cable.Config.Name}\"! ({cable.Rate:0} msg/s) — cable silenciado");
                LoopDetected?.Invoke(cable);
            }
        }

        foreach (var bridge in Bridges) bridge.Tick(TickSeconds);
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var c in Cables) c.Dispose();
        foreach (var b in Bridges) b.Dispose();
        Discovery?.Dispose();
        Settings.Save();
        try { _backend.Dispose(); } catch { }
    }
}
