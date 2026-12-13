using Windows.Devices.Midi2;
using Windows.Devices.Midi2.Transports.BasicLoopback;
using Windows.Devices.Midi2.Transports.Loopback;

namespace GLoop.App.Midi;

/// <summary>
/// Todo el contacto con Windows MIDI Services está en este archivo,
/// para que sea fácil de ajustar si el SDK cambia de nombres.
/// </summary>
internal static class MidiServices
{
    public static bool EnsureService(out string error)
    {
        error = "";
        try
        {
            if (!MidiApi.EnsureServiceAvailable())
            {
                error = "No se pudo iniciar el servicio MIDI de Windows. Reinicia la PC e inténtalo de nuevo.";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = "Esta versión de Windows todavía no trae Windows MIDI Services.\n\n" +
                    "GLoop necesita Windows 11 versión 25H2 o más reciente, con las actualizaciones al día " +
                    "(Configuración > Windows Update).\n\n" + ex.Message;
            return false;
        }
    }

    public static MidiSession CreateSession() => MidiSession.Create("GLoop");

    // ------------------------------------------------------------ cables MIDI 1.0 (un solo puerto)

    /// <summary>
    /// El loopback MIDI 1.0 "básico" todavía es un complemento opcional de Microsoft;
    /// si no está, los cables se arman con el loopback A/B que sí viene en Windows.
    /// </summary>
    public static bool BasicLoopbackAvailable
    {
        get
        {
            try { return MidiBasicLoopbackManager.IsTransportAvailable; }
            catch { return false; }
        }
    }

    public static (bool ok, string endpointId, Guid association, string error) CreateBasicLoopback(
        string name, string uniqueId)
    {
        var def = new MidiBasicLoopbackEndpointDefinition
        {
            Name = name,
            Description = "Cable MIDI virtual creado por GLoop",
            UniqueId = uniqueId,
        };
        var response = MidiBasicLoopbackManager.CreateTransientLoopback(new MidiBasicLoopbackCreationConfig(def));
        if (!response.Success)
            return (false, "", Guid.Empty, $"{response.ErrorMessage} ({response.ErrorCode})");
        return (true, response.CreatedLoopbackEntry.EndpointDeviceId, response.CreatedLoopbackEntry.AssociationId, "");
    }

    public static bool RemoveBasicLoopback(Guid association)
    {
        try
        {
            return MidiBasicLoopbackManager.RemoveTransientLoopback(new MidiBasicLoopbackRemovalConfig(association)).Success;
        }
        catch { return false; }
    }

    // ------------------------------------------------------------ par A/B (para el puente de red)

    public static (bool ok, string endpointA, string endpointB, Guid association, string error) CreateLoopbackPair(
        string nameA, string nameB, string uniqueIdA, string uniqueIdB)
    {
        var a = new MidiLoopbackEndpointDefinition
        {
            Name = nameA,
            Description = "Sesión de red RTP-MIDI de GLoop",
            UniqueId = uniqueIdA,
        };
        var b = new MidiLoopbackEndpointDefinition
        {
            Name = nameB,
            Description = "Lado interno de GLoop: no lo uses en tus programas",
            UniqueId = uniqueIdB,
        };
        var response = MidiLoopbackManager.CreateTransientLoopback(new MidiLoopbackCreationConfig(a, b));
        if (!response.Success)
            return (false, "", "", Guid.Empty, "El servicio MIDI no pudo crear el puerto (¿nombre repetido?).");
        var entry = response.CreatedLoopbackEntry;
        return (true, entry.EndpointA.EndpointDeviceId, entry.EndpointB.EndpointDeviceId, entry.AssociationId, "");
    }

    public static bool RemoveLoopbackPair(Guid association)
    {
        try
        {
            return MidiLoopbackManager.RemoveTransientLoopback(new MidiLoopbackRemovalConfig(association)).Success;
        }
        catch { return false; }
    }

    // ------------------------------------------------------------ conexiones

    public static MidiEndpointConnection? Open(MidiSession session, string endpointId,
        Action<uint[]> onMessage)
    {
        var conn = session.CreateEndpointConnection(endpointId);
        conn.MessageReceived += (_, args) =>
        {
            var words = ToWords(args.GetMessagePacket());
            if (words is not null) onMessage(words);
        };
        if (!conn.Open())
        {
            session.DisconnectEndpointConnection(conn.ConnectionId);
            return null;
        }
        return conn;
    }

    public static void Close(MidiSession session, MidiEndpointConnection? conn)
    {
        if (conn is null) return;
        try { session.DisconnectEndpointConnection(conn.ConnectionId); } catch { }
    }

    public static void Send(MidiEndpointConnection conn, uint[] words)
    {
        IMidiUniversalPacket packet = words.Length switch
        {
            1 => new MidiMessage32(MidiClock.Now, words[0]),
            2 => new MidiMessage64(MidiClock.Now, words[0], words[1]),
            3 => new MidiMessage96(MidiClock.Now, words[0], words[1], words[2]),
            _ => new MidiMessage128(MidiClock.Now, words[0], words[1], words[2], words[3]),
        };
        conn.SendSingleMessagePacket(packet);
    }

    private static uint[]? ToWords(IMidiUniversalPacket packet) => packet switch
    {
        MidiMessage32 m => new[] { m.Word0 },
        MidiMessage64 m => new[] { m.Word0, m.Word1 },
        MidiMessage96 m => new[] { m.Word0, m.Word1, m.Word2 },
        MidiMessage128 m => new[] { m.Word0, m.Word1, m.Word2, m.Word3 },
        _ => null,
    };
}
