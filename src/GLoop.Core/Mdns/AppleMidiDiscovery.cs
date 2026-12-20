using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace GLoop.Core.Mdns;

/// <summary>Una sesión RTP-MIDI encontrada en la red (Mac, iPad, otro PC con rtpMIDI…).</summary>
public sealed record DiscoveredSession(string InstanceName, string Host, int Port, IReadOnlyList<IPAddress> Addresses)
{
    public string DisplayName => InstanceName;
    public IPEndPoint? EndPoint => Addresses.Count > 0 ? new IPEndPoint(Addresses[0], Port) : null;
}

/// <summary>
/// Bonjour mínimo (mDNS / DNS-SD) para el servicio "_apple-midi._udp":
/// anuncia nuestras sesiones y encuentra las de otros equipos.
/// </summary>
public sealed class AppleMidiDiscovery : IDisposable
{
    public const string ServiceType = "_apple-midi._udp.local";
    private const string ServicesMeta = "_services._dns-sd._udp.local";
    private static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");
    private static readonly IPEndPoint GroupEndPoint = new(Group, 5353);
    private const uint Ttl = 120;

    private readonly object _lock = new();
    private readonly Dictionary<string, int> _advertised = new(StringComparer.OrdinalIgnoreCase); // instancia -> puerto
    private readonly Dictionary<string, string> _ptr = new(StringComparer.OrdinalIgnoreCase);       // instancia completa
    private readonly Dictionary<string, (string target, int port)> _srv = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<IPAddress>> _addresses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DiscoveredSession> _found = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cts = new();
    private WindowsBonjour? _bonjour;
    private UdpClient? _sock;
    private Timer? _browseTimer;

    public AppleMidiDiscovery()
    {
        HostName = SanitizeLabel(Environment.MachineName) + "-gloop.local";
    }

    public string HostName { get; }
    public bool IsRunning => _bonjour is not null || _sock is not null;

    public event Action<DiscoveredSession>? SessionFound;
    public event Action<DiscoveredSession>? SessionLost;
    public event Action<string>? Log;

    public IReadOnlyList<DiscoveredSession> Sessions
    {
        get { lock (_lock) return _found.Values.ToList(); }
    }

    /// <summary>Inicia el responder/buscador. Devuelve false si el puerto 5353 no está disponible.</summary>
    public bool Start()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var native = new WindowsBonjour(session =>
                {
                    lock (_lock) _found[session.InstanceName] = session;
                    SessionFound?.Invoke(session);
                }, name =>
                {
                    DiscoveredSession? gone;
                    lock (_lock) _found.Remove(name, out gone);
                    if (gone is not null) SessionLost?.Invoke(gone);
                }, message => Log?.Invoke(message));
                if (native.Start()) { _bonjour = native; return true; }
                native.Dispose();
            }
            var sock = new UdpClient(AddressFamily.InterNetwork);
            sock.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            if (OperatingSystem.IsWindows())
            {
                const int SIO_UDP_CONNRESET = -1744830452;
                sock.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
            }
            sock.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
            sock.MulticastLoopback = true;
            sock.Ttl = 255;

            bool joined = false;
            foreach (var addr in LocalAddresses())
            {
                try { sock.JoinMulticastGroup(Group, addr); joined = true; } catch (SocketException) { }
            }
            if (!joined) sock.JoinMulticastGroup(Group);

            _sock = sock;
            _ = ReceiveLoop();
            _browseTimer = new Timer(_ => Browse(), null, 0, 15_000);
            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Bonjour no disponible: {ex.Message}");
            return false;
        }
    }

    // ----------------------------------------------------------------- anuncio

    public void Advertise(string sessionName, int controlPort)
    {
        string instance = $"{SanitizeLabel(sessionName)}.{ServiceType}";
        if (_bonjour is not null) { _bonjour.Advertise(sessionName, controlPort); return; }
        lock (_lock) _advertised[instance] = controlPort;
        // Anuncio no solicitado (dos veces, como pide RFC 6762)
        Send(BuildAnswer(instance, controlPort, Ttl));
        _ = Task.Delay(1000).ContinueWith(_ => Send(BuildAnswer(instance, controlPort, Ttl)));
    }

    public void Unadvertise(string sessionName)
    {
        string instance = $"{SanitizeLabel(sessionName)}.{ServiceType}";
        if (_bonjour is not null) { _bonjour.Unadvertise(sessionName); return; }
        int port;
        lock (_lock)
        {
            if (!_advertised.Remove(instance, out port)) return;
        }
        Send(BuildAnswer(instance, port, 0)); // TTL 0 = "adiós"
    }

    private byte[] BuildAnswer(string instance, int port, uint ttl, bool includePtr = true)
    {
        var b = new DnsMessage.Builder(response: true);
        if (includePtr) b.Ptr(ServiceType, instance, ttl);
        b.Srv(instance, HostName, (ushort)port, ttl, additional: includePtr);
        b.Txt(instance, ttl, additional: includePtr);
        foreach (var a in LocalAddresses()) b.A(HostName, a, ttl, additional: true);
        return b.Build();
    }

    // ----------------------------------------------------------------- búsqueda

    public void Browse()
    {
        Send(new DnsMessage.Builder(response: false).Question(ServiceType, DnsType.Ptr).Build());
    }

    private async Task ReceiveLoop()
    {
        while (!_cts.IsCancellationRequested && _sock is not null)
        {
            UdpReceiveResult r;
            try { r = await _sock.ReceiveAsync(_cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            try { Handle(r.Buffer); }
            catch (Exception ex) { Log?.Invoke($"mDNS: paquete inválido ({ex.Message})"); }
        }
    }

    private void Handle(byte[] buf)
    {
        var (isResponse, questions, records) = DnsMessage.Parse(buf);
        if (!isResponse) { AnswerQuestions(questions); return; }

        var lost = new List<DiscoveredSession>();
        var newlyFound = new List<DiscoveredSession>();
        var needSrv = new List<string>();

        lock (_lock)
        {
            foreach (var rec in records)
            {
                switch (rec.Type)
                {
                    case DnsType.Ptr when rec.Name.Equals(ServiceType, StringComparison.OrdinalIgnoreCase) && rec.PtrTarget is not null:
                        if (_advertised.ContainsKey(rec.PtrTarget)) break; // es nuestra
                        if (rec.Ttl == 0)
                        {
                            _ptr.Remove(rec.PtrTarget);
                            if (_found.Remove(rec.PtrTarget, out var gone)) lost.Add(gone);
                        }
                        else
                        {
                            _ptr[rec.PtrTarget] = rec.PtrTarget;
                        }
                        break;
                    case DnsType.Srv when rec.SrvTarget is not null:
                        if (rec.Ttl > 0) _srv[rec.Name] = (rec.SrvTarget, rec.SrvPort);
                        break;
                    case DnsType.A when rec.Address is not null:
                        if (!_addresses.TryGetValue(rec.Name, out var set))
                            _addresses[rec.Name] = set = new HashSet<IPAddress>();
                        set.Add(rec.Address);
                        break;
                }
            }

            foreach (var instance in _ptr.Keys)
            {
                if (!_srv.TryGetValue(instance, out var srv)) { needSrv.Add(instance); continue; }
                if (!_addresses.TryGetValue(srv.target, out var addrs) || addrs.Count == 0) { needSrv.Add(instance); continue; }

                var session = new DiscoveredSession(
                    InstanceFromFullName(instance), srv.target, srv.port,
                    addrs.OrderBy(a => IsPrivate(a) ? 0 : 1).ToList());
                if (!_found.TryGetValue(instance, out var existing) || existing.Port != session.Port
                    || !existing.Addresses.SequenceEqual(session.Addresses))
                {
                    _found[instance] = session;
                    newlyFound.Add(session);
                }
            }
        }

        foreach (var s in lost) SessionLost?.Invoke(s);
        foreach (var s in newlyFound) SessionFound?.Invoke(s);
        foreach (var instance in needSrv.Distinct())
            Send(new DnsMessage.Builder(response: false).Question(instance, DnsType.Srv).Build());
    }

    private void AnswerQuestions(List<DnsQuestion> questions)
    {
        List<KeyValuePair<string, int>> mine;
        lock (_lock) mine = _advertised.ToList();
        if (mine.Count == 0) return;

        foreach (var q in questions)
        {
            if (q.Name.Equals(ServiceType, StringComparison.OrdinalIgnoreCase) && q.Type is DnsType.Ptr or DnsType.Any)
            {
                foreach (var (instance, port) in mine) Send(BuildAnswer(instance, port, Ttl));
            }
            else if (q.Name.Equals(ServicesMeta, StringComparison.OrdinalIgnoreCase))
            {
                Send(new DnsMessage.Builder(true).Ptr(ServicesMeta, ServiceType, Ttl).Build());
            }
            else if (q.Name.Equals(HostName, StringComparison.OrdinalIgnoreCase))
            {
                var b = new DnsMessage.Builder(true);
                foreach (var a in LocalAddresses()) b.A(HostName, a, Ttl);
                Send(b.Build());
            }
            else
            {
                foreach (var (instance, port) in mine)
                    if (q.Name.Equals(instance, StringComparison.OrdinalIgnoreCase))
                        Send(BuildAnswer(instance, port, Ttl, includePtr: false));
            }
        }
    }

    // ----------------------------------------------------------------- utilidades

    private void Send(byte[] packet)
    {
        try { _sock?.Send(packet, packet.Length, GroupEndPoint); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    public static IEnumerable<IPAddress> LocalAddresses()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            IPInterfaceProperties props;
            try { props = ni.GetIPProperties(); } catch { continue; }
            foreach (var ua in props.UnicastAddresses)
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                    yield return ua.Address;
        }
    }

    private static bool IsPrivate(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31);
    }

    private static string InstanceFromFullName(string full)
    {
        int idx = full.IndexOf("." + ServiceType, StringComparison.OrdinalIgnoreCase);
        return idx > 0 ? full[..idx] : full;
    }

    /// <summary>Las etiquetas DNS no pueden llevar puntos; se reemplazan.</summary>
    public static string SanitizeLabel(string s)
    {
        var clean = s.Replace('.', '-').Trim();
        return clean.Length > 60 ? clean[..60] : clean;
    }

    public void Dispose()
    {
        _bonjour?.Dispose();
        List<string> names;
        lock (_lock) names = _advertised.Keys.ToList();
        foreach (var n in names) Unadvertise(InstanceFromFullName(n));
        _browseTimer?.Dispose();
        _cts.Cancel();
        _sock?.Dispose();
        _sock = null;
    }
}
