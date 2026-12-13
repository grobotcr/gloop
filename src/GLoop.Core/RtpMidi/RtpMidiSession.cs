using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using GLoop.Core.Midi;

namespace GLoop.Core.RtpMidi;

/// <summary>
/// Una sesión RTP-MIDI (protocolo de sesión AppleMIDI + RFC 6295), compatible con
/// la "Red MIDI" de macOS/iOS y con rtpMIDI para Windows.
/// Usa dos puertos UDP: control (P) y datos (P+1).
/// </summary>
public sealed class RtpMidiSession : IDisposable
{
    private const uint ProtocolVersion = 2;
    private const byte PayloadType = 0x61; // 97
    private const int MaxCommandSection = 4000;

    private static readonly long StartTicks = Stopwatch.GetTimestamp();

    private readonly object _lock = new();
    private readonly Dictionary<uint, RtpMidiParticipant> _participants = new();
    private readonly Dictionary<uint, PendingInvite> _pendingInvites = new();
    private readonly CancellationTokenSource _cts = new();
    private UdpClient? _control;
    private UdpClient? _data;
    private Timer? _timer;
    private ushort _seq = (ushort)Random.Shared.Next(ushort.MaxValue);
    private bool _disposed;

    public RtpMidiSession(string name, int controlPort)
    {
        Name = name;
        ControlPort = controlPort;
        Ssrc = (uint)Random.Shared.NextInt64(1, uint.MaxValue);
    }

    public string Name { get; }
    public int ControlPort { get; private set; }
    public int DataPort => ControlPort + 1;
    public uint Ssrc { get; }

    /// <summary>Si es false, se rechazan las invitaciones entrantes.</summary>
    public bool AcceptInvitations { get; set; } = true;

    public event Action<RtpMidiParticipant>? ParticipantJoined;
    public event Action<RtpMidiParticipant, string>? ParticipantLeft;
    /// <summary>Un mensaje MIDI 1.0 completo recibido desde la red.</summary>
    public event Action<RtpMidiParticipant, byte[]>? MidiReceived;
    public event Action<string>? Log;

    public IReadOnlyList<RtpMidiParticipant> Participants
    {
        get { lock (_lock) return _participants.Values.Where(p => p.State == ParticipantState.Connected).ToList(); }
    }

    /// <summary>Reloj de sesión en unidades de 100 µs.</summary>
    public static ulong Now100us => (ulong)((Stopwatch.GetTimestamp() - StartTicks) * 10_000 / Stopwatch.Frequency);

    public void Start()
    {
        _control = CreateSocket(ControlPort);
        _data = CreateSocket(ControlPort + 1);
        _ = ReceiveLoop(_control, isControl: true);
        _ = ReceiveLoop(_data, isControl: false);
        _timer = new Timer(_ => OnTimer(), null, 250, 250);
        Log?.Invoke($"Sesión \"{Name}\" escuchando en UDP {ControlPort}/{DataPort}");
    }

    private static UdpClient CreateSocket(int port)
    {
        var client = new UdpClient(AddressFamily.InterNetwork);
        if (OperatingSystem.IsWindows())
        {
            // Evita que un "puerto inalcanzable" (ICMP) rompa la recepción en Windows.
            const int SIO_UDP_CONNRESET = -1744830452;
            client.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
        }
        client.Client.Bind(new IPEndPoint(IPAddress.Any, port));
        return client;
    }

    // ------------------------------------------------------------------ envío MIDI

    /// <summary>Envía uno o varios mensajes MIDI 1.0 completos a todos los participantes.</summary>
    public void Send(params byte[][] messages)
    {
        if (_data is null || messages.Length == 0) return;
        List<RtpMidiParticipant> targets;
        lock (_lock) targets = _participants.Values
            .Where(p => p.State == ParticipantState.Connected && p.DataEndPoint is not null).ToList();
        if (targets.Count == 0) return;

        foreach (var section in BuildCommandSections(messages))
        {
            var packet = BuildRtpPacket(section);
            foreach (var p in targets) SafeSend(_data, packet, p.DataEndPoint!);
        }
    }

    /// <summary>Agrupa mensajes en listas de comandos RTP-MIDI (y trocea SysEx muy largos).</summary>
    internal static IEnumerable<byte[]> BuildCommandSections(IEnumerable<byte[]> messages)
    {
        var current = new List<byte>();
        foreach (var msg in messages)
        {
            foreach (var piece in SegmentIfNeeded(msg))
            {
                if (current.Count > 0 && current.Count + 1 + piece.Length > MaxCommandSection)
                {
                    yield return current.ToArray();
                    current.Clear();
                }
                if (current.Count > 0) current.Add(0x00); // delta time 0 entre comandos
                current.AddRange(piece);
            }
        }
        if (current.Count > 0) yield return current.ToArray();
    }

    private static IEnumerable<byte[]> SegmentIfNeeded(byte[] msg)
    {
        if (msg.Length <= MaxCommandSection || msg[0] != 0xF0)
        {
            yield return msg;
            yield break;
        }
        // SysEx segmentado según RFC 6295: F0..F0, F7..F0, ..., F7..F7
        int body = msg.Length - 2; // sin F0 ni F7
        int chunk = MaxCommandSection - 2;
        for (int off = 0; off < body; off += chunk)
        {
            int len = Math.Min(chunk, body - off);
            bool first = off == 0, last = off + len >= body;
            var seg = new byte[len + 2];
            seg[0] = first ? (byte)0xF0 : (byte)0xF7;
            Array.Copy(msg, 1 + off, seg, 1, len);
            seg[^1] = last ? (byte)0xF7 : (byte)0xF0;
            yield return seg;
        }
    }

    private byte[] BuildRtpPacket(byte[] commandList)
    {
        int len = commandList.Length;
        bool longHeader = len > 15;
        var packet = new byte[12 + (longHeader ? 2 : 1) + len];
        packet[0] = 0x80;
        packet[1] = PayloadType;
        ushort seq;
        lock (_lock) seq = _seq++;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), seq);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), (uint)Now100us);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), Ssrc);
        int pos = 12;
        if (longHeader)
        {
            packet[pos++] = (byte)(0x80 | ((len >> 8) & 0x0F)); // B=1, J=0, Z=0, P=0
            packet[pos++] = (byte)(len & 0xFF);
        }
        else
        {
            packet[pos++] = (byte)len;
        }
        Buffer.BlockCopy(commandList, 0, packet, pos, len);
        return packet;
    }

    // ------------------------------------------------------------------ invitaciones

    /// <summary>Conecta con un equipo remoto (su puerto de control, normalmente 5004).</summary>
    public async Task<bool> InviteAsync(IPEndPoint remoteControl, CancellationToken ct = default)
    {
        if (_control is null || _data is null) throw new InvalidOperationException("La sesión no está iniciada.");
        uint token = (uint)Random.Shared.NextInt64(1, uint.MaxValue);
        var invite = new PendingInvite(remoteControl);
        lock (_lock) _pendingInvites[token] = invite;

        try
        {
            // Fase 1: puerto de control
            if (!await SendUntil(_control, BuildInvitation("IN", token), remoteControl, invite.ControlOk.Task, ct))
                return false;

            // Fase 2: puerto de datos
            var remoteData = new IPEndPoint(remoteControl.Address, remoteControl.Port + 1);
            if (!await SendUntil(_data, BuildInvitation("IN", token), remoteData, invite.DataOk.Task, ct))
                return false;
            return true;
        }
        finally
        {
            lock (_lock) _pendingInvites.Remove(token);
        }
    }

    private static async Task<bool> SendUntil(UdpClient sock, byte[] packet, IPEndPoint to, Task<bool> done, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 12 && !ct.IsCancellationRequested; attempt++)
        {
            SafeSend(sock, packet, to);
            var finished = await Task.WhenAny(done, Task.Delay(1000, ct)).ConfigureAwait(false);
            if (finished == done) return done.Result;
        }
        return false;
    }

    public void Disconnect(RtpMidiParticipant participant)
    {
        if (_control is not null)
            SafeSend(_control, BuildEnd(participant.InitiatorToken), participant.ControlEndPoint);
        RemoveParticipant(participant.Ssrc, "desconectado");
    }

    private byte[] BuildInvitation(string command, uint token)
    {
        var name = Encoding.UTF8.GetBytes(Name);
        var packet = new byte[16 + name.Length + 1];
        packet[0] = 0xFF; packet[1] = 0xFF;
        packet[2] = (byte)command[0]; packet[3] = (byte)command[1];
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), ProtocolVersion);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), token);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12), Ssrc);
        Buffer.BlockCopy(name, 0, packet, 16, name.Length);
        return packet; // termina en 0 (byte final ya está en cero)
    }

    private byte[] BuildSimple(string command, uint token)
    {
        var packet = new byte[16];
        packet[0] = 0xFF; packet[1] = 0xFF;
        packet[2] = (byte)command[0]; packet[3] = (byte)command[1];
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), ProtocolVersion);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), token);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12), Ssrc);
        return packet;
    }

    private byte[] BuildEnd(uint token) => BuildSimple("BY", token);

    private byte[] BuildSync(byte count, ulong t1, ulong t2, ulong t3)
    {
        var packet = new byte[36];
        packet[0] = 0xFF; packet[1] = 0xFF; packet[2] = (byte)'C'; packet[3] = (byte)'K';
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), Ssrc);
        packet[8] = count;
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(12), t1);
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(20), t2);
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(28), t3);
        return packet;
    }

    // ------------------------------------------------------------------ recepción

    private async Task ReceiveLoop(UdpClient sock, bool isControl)
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await sock.ReceiveAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            try
            {
                HandlePacket(result.Buffer, result.RemoteEndPoint, isControl);
            }
            catch (Exception ex)
            {
                Log?.Invoke($"Paquete inválido de {result.RemoteEndPoint}: {ex.Message}");
            }
        }
    }

    private void HandlePacket(byte[] buf, IPEndPoint from, bool isControl)
    {
        if (buf.Length >= 4 && buf[0] == 0xFF && buf[1] == 0xFF)
        {
            string cmd = Encoding.ASCII.GetString(buf, 2, 2);
            switch (cmd)
            {
                case "IN": OnInvitation(buf, from, isControl); break;
                case "OK": OnAccepted(buf, from, isControl); break;
                case "NO": OnRejected(buf); break;
                case "BY": OnEnd(buf); break;
                case "CK": if (!isControl) OnSync(buf, from); break;
                case "RS": break; // feedback del receptor: no usamos journal, se ignora
            }
            return;
        }

        if (!isControl && buf.Length >= 13 && (buf[0] & 0xC0) == 0x80)
            OnRtp(buf);
    }

    private static (uint token, uint ssrc, string name) ParseInvitation(byte[] buf)
    {
        uint token = buf.Length >= 12 ? BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(8)) : 0;
        uint ssrc = buf.Length >= 16 ? BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(12)) : 0;
        string name = "";
        if (buf.Length > 16)
        {
            int end = Array.IndexOf(buf, (byte)0, 16);
            if (end < 0) end = buf.Length;
            name = Encoding.UTF8.GetString(buf, 16, end - 16);
        }
        return (token, ssrc, name);
    }

    private void OnInvitation(byte[] buf, IPEndPoint from, bool isControl)
    {
        var (token, ssrc, name) = ParseInvitation(buf);
        var sock = isControl ? _control! : _data!;

        if (!AcceptInvitations)
        {
            SafeSend(sock, BuildSimple("NO", token), from);
            return;
        }

        SafeSend(sock, BuildInvitation("OK", token), from);

        RtpMidiParticipant? joined = null;
        lock (_lock)
        {
            if (isControl)
            {
                if (!_participants.TryGetValue(ssrc, out var p))
                {
                    p = new RtpMidiParticipant(ssrc, name, from, weInitiated: false, token);
                    _participants[ssrc] = p;
                }
                p.ControlEndPoint = from;
                p.State = ParticipantState.ControlConnected;
            }
            else
            {
                if (!_participants.TryGetValue(ssrc, out var p))
                {
                    // Invitación de datos sin la de control: se acepta igual.
                    var control = new IPEndPoint(from.Address, Math.Max(1, from.Port - 1));
                    p = new RtpMidiParticipant(ssrc, name, control, weInitiated: false, token);
                    _participants[ssrc] = p;
                }
                p.DataEndPoint = from;
                p.LastSeen = DateTime.UtcNow;
                if (p.State != ParticipantState.Connected)
                {
                    p.State = ParticipantState.Connected;
                    joined = p;
                }
            }
        }
        if (joined is not null)
        {
            Log?.Invoke($"Conectado: {joined.Name} ({from.Address})");
            ParticipantJoined?.Invoke(joined);
        }
    }

    private void OnAccepted(byte[] buf, IPEndPoint from, bool isControl)
    {
        var (token, ssrc, name) = ParseInvitation(buf);
        PendingInvite? invite;
        RtpMidiParticipant? joined = null;
        lock (_lock)
        {
            if (!_pendingInvites.TryGetValue(token, out invite)) return;
            if (isControl)
            {
                if (!_participants.TryGetValue(ssrc, out var p))
                {
                    p = new RtpMidiParticipant(ssrc, name, from, weInitiated: true, token);
                    _participants[ssrc] = p;
                }
                p.State = ParticipantState.ControlConnected;
            }
            else if (_participants.TryGetValue(ssrc, out var p))
            {
                p.DataEndPoint = from;
                p.LastSeen = DateTime.UtcNow;
                p.SyncCount = 0;
                p.NextSync = DateTime.UtcNow; // sincronizar de inmediato
                if (p.State != ParticipantState.Connected)
                {
                    p.State = ParticipantState.Connected;
                    joined = p;
                }
            }
        }
        if (isControl) invite.ControlOk.TrySetResult(true);
        else invite.DataOk.TrySetResult(true);

        if (joined is not null)
        {
            Log?.Invoke($"Conectado: {joined.Name} ({from.Address})");
            ParticipantJoined?.Invoke(joined);
        }
    }

    private void OnRejected(byte[] buf)
    {
        var (token, _, _) = ParseInvitation(buf);
        lock (_lock)
        {
            if (_pendingInvites.TryGetValue(token, out var invite))
            {
                invite.ControlOk.TrySetResult(false);
                invite.DataOk.TrySetResult(false);
            }
        }
    }

    private void OnEnd(byte[] buf)
    {
        if (buf.Length < 16) return;
        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(12));
        RemoveParticipant(ssrc, "el equipo remoto cerró la sesión");
    }

    private void RemoveParticipant(uint ssrc, string reason)
    {
        RtpMidiParticipant? p;
        bool wasConnected;
        lock (_lock)
        {
            if (!_participants.Remove(ssrc, out p)) return;
            wasConnected = p.State == ParticipantState.Connected;
        }
        Log?.Invoke($"Desconectado: {p.Name} ({reason})");
        if (wasConnected) ParticipantLeft?.Invoke(p, reason);
    }

    private void OnSync(byte[] buf, IPEndPoint from)
    {
        if (buf.Length < 36) return;
        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(4));
        byte count = buf[8];
        ulong t1 = BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(12));
        ulong t2 = BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(20));
        ulong t3 = BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(28));

        RtpMidiParticipant? p;
        lock (_lock)
        {
            _participants.TryGetValue(ssrc, out p);
            if (p is not null) p.LastSeen = DateTime.UtcNow;
        }

        switch (count)
        {
            case 0:
                SafeSend(_data!, BuildSync(1, t1, Now100us, 0), from);
                break;
            case 1:
            {
                ulong now = Now100us;
                SafeSend(_data!, BuildSync(2, t1, t2, now), from);
                if (p is not null) p.LatencyMs = (now - t1) / 2.0 / 10.0;
                break;
            }
            case 2:
                if (p is not null) p.LatencyMs = (Now100us - t2) / 2.0 / 10.0;
                break;
        }
    }

    private void OnRtp(byte[] buf)
    {
        int cc = buf[0] & 0x0F;
        bool hasPadding = (buf[0] & 0x20) != 0;
        bool hasExtension = (buf[0] & 0x10) != 0;
        ushort seq = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(2));
        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(8));

        int pos = 12 + cc * 4;
        int end = buf.Length;
        if (hasPadding) end -= buf[^1];
        if (hasExtension && pos + 4 <= end)
            pos += 4 + BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(pos + 2)) * 4;
        if (pos >= end) return;

        RtpMidiParticipant? p;
        lock (_lock)
        {
            if (!_participants.TryGetValue(ssrc, out p) || p.State != ParticipantState.Connected) return;
            p.LastSeen = DateTime.UtcNow;
            p.LastReceivedSeq = seq;
            p.FeedbackPending = true;
        }

        // Cabecera de la sección de comandos MIDI
        byte h = buf[pos++];
        bool b = (h & 0x80) != 0;
        bool z = (h & 0x20) != 0;
        bool phantom = (h & 0x10) != 0;
        int len = h & 0x0F;
        if (b)
        {
            if (pos >= end) return;
            len = (len << 8) | buf[pos++];
        }
        int listEnd = Math.Min(end, pos + len);

        var messages = ParseCommandList(buf.AsSpan(pos, listEnd - pos), z, phantom, p);
        foreach (var m in messages) MidiReceived?.Invoke(p, m);
    }

    /// <summary>Lee la lista de comandos MIDI de RFC 6295 (delta times, running status, SysEx).</summary>
    internal static List<byte[]> ParseCommandList(ReadOnlySpan<byte> list, bool firstHasDelta, bool phantomStatus, RtpMidiParticipant? state)
    {
        var result = new List<byte[]>();
        byte running = state?.RunningStatus ?? 0;
        if (!phantomStatus) running = 0;
        int i = 0;
        bool first = true;

        while (i < list.Length)
        {
            if (!first || firstHasDelta)
            {
                // delta time: 1 a 4 bytes de 7 bits
                for (int k = 0; k < 4 && i < list.Length; k++)
                    if ((list[i++] & 0x80) == 0) break;
                if (i >= list.Length) break;
            }
            first = false;

            byte status;
            if ((list[i] & 0x80) != 0) status = list[i++];
            else if (running != 0) status = running;
            else break; // sin running status válido: no se puede seguir

            if (status == 0xF0 || status == 0xF7)
            {
                int start = i;
                while (i < list.Length && list[i] != 0xF7 && list[i] != 0xF0 && list[i] != 0xF4) i++;
                if (i >= list.Length) break;
                byte terminator = list[i++];
                var data = list.Slice(start, i - 1 - start);

                if (terminator == 0xF4) { if (state is not null) state.SysexBuffer = null; }
                else if (status == 0xF0 && terminator == 0xF7)
                {
                    var msg = new byte[data.Length + 2];
                    msg[0] = 0xF0; data.CopyTo(msg.AsSpan(1)); msg[^1] = 0xF7;
                    result.Add(msg);
                }
                else if (status == 0xF0 && terminator == 0xF0)
                {
                    if (state is not null) { state.SysexBuffer = new List<byte> { 0xF0 }; state.SysexBuffer.AddRange(data.ToArray()); }
                }
                else if (status == 0xF7 && state?.SysexBuffer is not null)
                {
                    state.SysexBuffer.AddRange(data.ToArray());
                    if (terminator == 0xF7)
                    {
                        state.SysexBuffer.Add(0xF7);
                        result.Add(state.SysexBuffer.ToArray());
                        state.SysexBuffer = null;
                    }
                }
                running = 0;
                continue;
            }

            int dataLen = MidiMessageReader.DataLength(status);
            if (i + dataLen > list.Length) break;
            var message = new byte[1 + dataLen];
            message[0] = status;
            for (int d = 0; d < dataLen; d++) message[1 + d] = (byte)(list[i + d] & 0x7F);
            i += dataLen;
            result.Add(message);

            if (status < 0xF0) running = status;
            else if (!MidiMessageReader.IsRealtime(status)) running = 0;
        }

        if (state is not null) state.RunningStatus = running;
        return result;
    }

    // ------------------------------------------------------------------ mantenimiento

    private void OnTimer()
    {
        if (_disposed) return;
        var now = DateTime.UtcNow;
        List<RtpMidiParticipant> snapshot;
        lock (_lock) snapshot = _participants.Values.ToList();

        foreach (var p in snapshot)
        {
            // Tiempo de espera: el iniciador sincroniza cada ~10 s; 60 s sin nada = caído.
            if ((now - p.LastSeen).TotalSeconds > 60)
            {
                RemoveParticipant(p.Ssrc, "sin respuesta");
                continue;
            }
            if (p.State != ParticipantState.Connected) continue;

            if (p.WeInitiated && p.DataEndPoint is not null && now >= p.NextSync)
            {
                SafeSend(_data!, BuildSync(0, Now100us, 0, 0), p.DataEndPoint);
                p.SyncCount++;
                p.NextSync = now.AddSeconds(p.SyncCount < 6 ? 1.5 : 10);
            }

            if (p.FeedbackPending && _control is not null)
            {
                p.FeedbackPending = false;
                var rs = new byte[12];
                rs[0] = 0xFF; rs[1] = 0xFF; rs[2] = (byte)'R'; rs[3] = (byte)'S';
                BinaryPrimitives.WriteUInt32BigEndian(rs.AsSpan(4), Ssrc);
                BinaryPrimitives.WriteUInt16BigEndian(rs.AsSpan(8), p.LastReceivedSeq);
                SafeSend(_control, rs, p.ControlEndPoint);
            }
        }
    }

    private static void SafeSend(UdpClient sock, byte[] packet, IPEndPoint to)
    {
        try { sock.Send(packet, packet.Length, to); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        List<RtpMidiParticipant> all;
        lock (_lock) all = _participants.Values.ToList();
        foreach (var p in all)
            if (_control is not null) SafeSend(_control, BuildEnd(p.InitiatorToken), p.ControlEndPoint);

        _disposed = true;
        _timer?.Dispose();
        _cts.Cancel();
        _control?.Dispose();
        _data?.Dispose();
        lock (_lock) _participants.Clear();
    }

    private sealed class PendingInvite
    {
        public PendingInvite(IPEndPoint remote) => Remote = remote;
        public IPEndPoint Remote { get; }
        public TaskCompletionSource<bool> ControlOk { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> DataOk { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
