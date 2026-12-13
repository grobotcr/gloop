using GLoop.Core.Midi;
using Windows.Devices.Midi2;

namespace GLoop.App.Midi;

/// <summary>
/// Motor para Windows 11 25H2+: cada puerto es un loopback A/B de Windows MIDI Services.
/// Los programas usan el lado A (con el nombre pedido); GLoop usa el lado B, "(GLoop interno)".
/// </summary>
internal sealed class WindowsMidiServicesBackend : IMidiBackend
{
    private readonly MidiSession _session = MidiServices.CreateSession();

    public string DisplayName => "Windows MIDI Services";

    public IMidiPort CreatePort(string name, string uniqueId, Action<byte[]> fromApps)
    {
        var (ok, _, endpointB, association, error) = MidiServices.CreateLoopbackPair(
            name, $"{name} (GLoop interno)", $"gloop-{uniqueId}-a", $"gloop-{uniqueId}-b");
        if (!ok) throw new MidiBackendException(error);

        var converter = new UmpToMidi1Converter();
        var conn = MidiServices.Open(_session, endpointB, words =>
        {
            var msg = converter.Convert(words);
            if (msg is not null) fromApps(msg);
        });
        if (conn is null)
        {
            MidiServices.RemoveLoopbackPair(association);
            throw new MidiBackendException("no se pudo abrir el lado interno del puerto.");
        }
        return new Port(_session, conn, association);
    }

    /// <summary>Borra un par que quedó vivo si GLoop se cerró de golpe.</summary>
    public static void RemoveLeftover(Guid association) => MidiServices.RemoveLoopbackPair(association);

    public void Dispose()
    {
        try { _session.Dispose(); } catch { }
    }

    internal sealed class Port : IMidiPort
    {
        private readonly MidiSession _session;
        private MidiEndpointConnection? _conn;

        public Port(MidiSession session, MidiEndpointConnection conn, Guid association)
        {
            _session = session;
            _conn = conn;
            Association = association;
        }

        public Guid Association { get; }

        public void Send(byte[] message)
        {
            var conn = _conn;
            if (conn is null) return;
            foreach (var words in Midi1ToUmp.Convert(message)) MidiServices.Send(conn, words);
        }

        public void Dispose()
        {
            MidiServices.Close(_session, _conn);
            _conn = null;
            MidiServices.RemoveLoopbackPair(Association);
        }
    }
}
