using System.Collections.Concurrent;
using System.Net;
using GLoop.Core.Mdns;
using GLoop.Core.Midi;
using GLoop.Core.RtpMidi;
using Windows.Devices.Midi2;

namespace GLoop.App.Midi;

/// <summary>
/// Una sesión de red al estilo rtpMIDI: crea un puerto MIDI en Windows con el
/// nombre de la sesión y lo une con los equipos conectados por RTP-MIDI.
///
///   programas &lt;-&gt; [puerto "Nombre"] = loopback A/B = [lado interno] &lt;-&gt; GLoop &lt;-&gt; red
/// </summary>
internal sealed class NetworkBridge : IDisposable
{
    private readonly MidiSession _session;
    private readonly AppleMidiDiscovery? _discovery;
    private readonly Action<string> _log;
    private readonly UmpToMidi1Converter _toMidi1 = new();
    private readonly ConcurrentDictionary<string, DateTime> _connecting = new();
    private RtpMidiSession? _rtp;
    private MidiEndpointConnection? _inner;
    private Guid _association;
    private long _inCount, _outCount, _lastIn, _lastOut;

    public NetworkBridge(MidiSession session, NetworkSessionConfig config, AppleMidiDiscovery? discovery, Action<string> log)
    {
        _session = session;
        Config = config;
        _discovery = discovery;
        _log = log;
    }

    public NetworkSessionConfig Config { get; }
    public bool Running => _rtp is not null;
    public string? Error { get; private set; }
    public IReadOnlyList<RtpMidiParticipant> Participants => _rtp?.Participants ?? Array.Empty<RtpMidiParticipant>();
    public double InRate { get; private set; }
    public double OutRate { get; private set; }

    public bool Start()
    {
        if (Running) return true;
        if (Config.LastAssociationId is Guid old) MidiServices.RemoveLoopbackPair(old);

        // 1. Sesión RTP-MIDI (puertos UDP)
        var rtp = new RtpMidiSession(Config.Name, Config.Port) { AcceptInvitations = Config.AcceptInvitations };
        try
        {
            rtp.Start();
        }
        catch (Exception ex)
        {
            rtp.Dispose();
            Error = $"El puerto UDP {Config.Port}/{Config.Port + 1} está ocupado ({ex.Message}). " +
                    "¿Está abierto rtpMIDI u otra sesión? Usa otro puerto.";
            return false;
        }

        // 2. Puerto MIDI en Windows
        var (ok, _, endpointB, association, error) = MidiServices.CreateLoopbackPair(
            Config.Name, $"{Config.Name} (GLoop interno)", $"gloop-net-{Config.Id}-a", $"gloop-net-{Config.Id}-b");
        if (!ok)
        {
            rtp.Dispose();
            Error = error;
            return false;
        }
        _association = association;
        Config.LastAssociationId = association;

        // 3. Puente: lo que los programas envían al puerto -> red
        _inner = MidiServices.Open(_session, endpointB, words =>
        {
            var msg = _toMidi1.Convert(words);
            if (msg is null) return;
            Interlocked.Increment(ref _outCount);
            _rtp?.Send(msg);
        });

        // 4. Puente: red -> puerto
        rtp.MidiReceived += (_, msg) =>
        {
            var conn = _inner;
            if (conn is null) return;
            Interlocked.Increment(ref _inCount);
            foreach (var words in Midi1ToUmp.Convert(msg))
                MidiServices.Send(conn, words);
        };
        rtp.ParticipantJoined += p => _log($"[{Config.Name}] conectado: {p.Name} ({p.ControlEndPoint.Address})");
        rtp.ParticipantLeft += (p, why) => _log($"[{Config.Name}] desconectado: {p.Name} — {why}");

        _rtp = rtp;
        Error = null;
        _discovery?.Advertise(Config.Name, Config.Port);
        _log($"[{Config.Name}] sesión de red activa en el puerto {Config.Port}");
        return true;
    }

    public void Stop()
    {
        _discovery?.Unadvertise(Config.Name);
        _rtp?.Dispose();
        _rtp = null;
        MidiServices.Close(_session, _inner);
        _inner = null;
        if (_association != Guid.Empty)
        {
            MidiServices.RemoveLoopbackPair(_association);
            _association = Guid.Empty;
            Config.LastAssociationId = null;
        }
        InRate = OutRate = 0;
    }

    public void Disconnect(RtpMidiParticipant p) => _rtp?.Disconnect(p);

    /// <summary>Conecta con "ip", "ip:puerto", "nombre.local:puerto" o el nombre Bonjour de una sesión.</summary>
    public async Task<bool> ConnectAsync(string target)
    {
        var rtp = _rtp;
        if (rtp is null) return false;

        var endpoint = await ResolveAsync(target);
        if (endpoint is null)
        {
            _log($"[{Config.Name}] no se encontró \"{target}\"");
            return false;
        }
        _log($"[{Config.Name}] invitando a {target} ({endpoint})…");
        bool ok = await rtp.InviteAsync(endpoint);
        if (!ok) _log($"[{Config.Name}] {target} no respondió o rechazó la invitación");
        return ok;
    }

    private async Task<IPEndPoint?> ResolveAsync(string target)
    {
        target = target.Trim();
        var found = _discovery?.Sessions.FirstOrDefault(s =>
            s.InstanceName.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (found?.EndPoint is not null) return found.EndPoint;

        string host = target;
        int port = 5004;
        int colon = target.LastIndexOf(':');
        if (colon > 0 && int.TryParse(target[(colon + 1)..], out var p)) { host = target[..colon]; port = p; }

        if (IPAddress.TryParse(host, out var ip)) return new IPEndPoint(ip, port);
        try
        {
            var addrs = await Dns.GetHostAddressesAsync(host);
            var v4 = addrs.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
            return v4 is null ? null : new IPEndPoint(v4, port);
        }
        catch { return null; }
    }

    /// <summary>Medición de tráfico y reconexión automática.</summary>
    public void Tick(double seconds)
    {
        long i = Interlocked.Read(ref _inCount), o = Interlocked.Read(ref _outCount);
        InRate = (i - _lastIn) / seconds; OutRate = (o - _lastOut) / seconds;
        _lastIn = i; _lastOut = o;

        if (!Running) return;
        foreach (var target in Config.AutoConnect)
        {
            if (IsConnectedTo(target)) continue;
            if (_connecting.TryGetValue(target, out var since) && (DateTime.UtcNow - since).TotalSeconds < 15) continue;
            _connecting[target] = DateTime.UtcNow;
            _ = ConnectAsync(target);
        }
    }

    private bool IsConnectedTo(string target)
    {
        target = target.Trim();
        foreach (var p in Participants)
        {
            if (p.Name.Equals(target, StringComparison.OrdinalIgnoreCase)) return true;
            var addr = p.ControlEndPoint.Address.ToString();
            if (target == addr || target.StartsWith(addr + ":", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public void Dispose() => Stop();
}
