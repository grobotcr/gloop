using System.Net;

namespace GLoop.Core.RtpMidi;

public enum ParticipantState
{
    Inviting,
    ControlConnected,
    Connected,
}

/// <summary>Un equipo remoto conectado a una sesión RTP-MIDI.</summary>
public sealed class RtpMidiParticipant
{
    internal RtpMidiParticipant(uint ssrc, string name, IPEndPoint controlEndPoint, bool weInitiated, uint token)
    {
        Ssrc = ssrc;
        Name = name;
        ControlEndPoint = controlEndPoint;
        WeInitiated = weInitiated;
        InitiatorToken = token;
        LastSeen = DateTime.UtcNow;
    }

    public uint Ssrc { get; internal set; }
    public string Name { get; internal set; }
    public IPEndPoint ControlEndPoint { get; internal set; }
    public IPEndPoint? DataEndPoint { get; internal set; }
    public bool WeInitiated { get; }
    public ParticipantState State { get; internal set; }

    /// <summary>Latencia estimada en milisegundos (mitad del tiempo de ida y vuelta).</summary>
    public double LatencyMs { get; internal set; }

    internal uint InitiatorToken { get; }
    internal DateTime LastSeen { get; set; }
    internal ushort LastReceivedSeq { get; set; }
    internal bool FeedbackPending { get; set; }
    internal int SyncCount { get; set; }
    internal DateTime NextSync { get; set; }

    // Estado del lector de mensajes entrantes
    internal byte RunningStatus { get; set; }
    internal List<byte>? SysexBuffer { get; set; }

    public override string ToString() => $"{Name} ({ControlEndPoint.Address})";
}
