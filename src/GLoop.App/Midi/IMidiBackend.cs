namespace GLoop.App.Midi;

/// <summary>
/// Un puerto MIDI que GLoop publica en Windows con un nombre.
/// Los programas lo ven como entrada y salida con ese nombre.
/// </summary>
internal interface IMidiPort : IDisposable
{
    /// <summary>Entrega un mensaje MIDI 1.0 completo a los programas que leen de este puerto.</summary>
    void Send(byte[] message);
}

/// <summary>El "motor" que crea los puertos: Windows MIDI Services o el driver virtualMIDI.</summary>
internal interface IMidiBackend : IDisposable
{
    /// <summary>Nombre para mostrar en la app (pestaña Registro y ventana).</summary>
    string DisplayName { get; }

    /// <summary>
    /// Crea un puerto. <paramref name="fromApps"/> recibe cada mensaje MIDI 1.0 completo
    /// que un programa envía a ese puerto (puede llamarse desde otro hilo).
    /// </summary>
    IMidiPort CreatePort(string name, string uniqueId, Action<byte[]> fromApps);
}

internal sealed class MidiBackendException : Exception
{
    public MidiBackendException(string message) : base(message) { }
}

internal static class MidiBackends
{
    /// <summary>
    /// Elige el motor: Windows MIDI Services (Windows 11 25H2+) o, si no está,
    /// el driver virtualMIDI que instalan loopMIDI y rtpMIDI (Windows 7 a 11).
    /// </summary>
    public static IMidiBackend? Detect(out string error)
    {
        string? wmsError = null;

        // Windows MIDI Services solo existe desde Windows 11 25H2 (compilación 26200).
        if (Environment.OSVersion.Version.Build >= 26100)
        {
            try
            {
                if (MidiServices.EnsureService(out var e)) { error = ""; return new WindowsMidiServicesBackend(); }
                wmsError = e;
            }
            catch (Exception ex) { wmsError = ex.Message; }
        }

        if (TeVirtualMidiBackend.IsAvailable(out var version))
        {
            error = "";
            return new TeVirtualMidiBackend(version);
        }

        error =
            "GLoop necesita uno de estos dos para crear puertos MIDI:\n\n" +
            "• Windows 11 versión 25H2 o más reciente (trae Windows MIDI Services), o\n" +
            "• loopMIDI o rtpMIDI de Tobias Erichsen instalado (gratis, funciona en Windows 10).\n\n" +
            "Instala loopMIDI desde https://www.tobias-erichsen.de/software/loopmidi.html " +
            "y vuelve a abrir GLoop." +
            (wmsError is null ? "" : $"\n\nDetalle: {wmsError}");
        return null;
    }
}
