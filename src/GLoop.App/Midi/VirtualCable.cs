using Windows.Devices.Midi2;

namespace GLoop.App.Midi;

public enum CableState { Off, On, Muted, Error }

/// <summary>
/// Un cable MIDI virtual al estilo LoopBe1: lo que un programa envía a este
/// puerto lo reciben todos los programas que lo tengan abierto como entrada.
/// GLoop además lo escucha para mostrar actividad y detectar bucles.
///
/// Dos formas de armarlo, según lo que tenga Windows:
///  - Loopback MIDI 1.0 básico (complemento opcional de Microsoft): un solo puerto, directo.
///  - Loopback A/B (incluido en Windows 11 25H2): los programas usan el lado A y GLoop
///    devuelve por el lado B todo lo que llega, así A se comporta como un solo cable.
/// </summary>
internal sealed class VirtualCable : IDisposable
{
    private readonly MidiSession _session;
    private MidiEndpointConnection? _connection;
    private Guid _association;
    private bool _usingPair;
    private long _count;
    private long _lastCount;

    public VirtualCable(MidiSession session, CableConfig config)
    {
        _session = session;
        Config = config;
    }

    public CableConfig Config { get; }
    public CableState State { get; private set; } = CableState.Off;
    public string? Error { get; private set; }
    /// <summary>Mensajes por segundo medidos en el último intervalo.</summary>
    public double Rate { get; private set; }
    public bool HadActivity { get; private set; }

    public bool Enable()
    {
        if (State == CableState.On) return true;

        // Si quedó vivo de una ejecución anterior, se borra primero.
        if (Config.LastAssociationId is Guid old)
        {
            MidiServices.RemoveBasicLoopback(old);
            MidiServices.RemoveLoopbackPair(old);
        }

        bool ok = MidiServices.BasicLoopbackAvailable ? EnableBasic(out var error) : EnablePair(out error);
        if (!ok)
        {
            State = CableState.Error;
            Error = $"No se pudo crear \"{Config.Name}\": {error} " +
                    "Si GLoop se cerró de golpe, reinicia la PC o cambia el nombre del cable.";
            return false;
        }

        Config.LastAssociationId = _association;
        State = CableState.On;
        Error = null;
        return true;
    }

    private bool EnableBasic(out string error)
    {
        var (ok, endpointId, association, err) =
            MidiServices.CreateBasicLoopback(Config.Name, $"gloop-{Config.Id}");
        error = err;
        if (!ok) return false;

        _association = association;
        _usingPair = false;
        _connection = MidiServices.Open(_session, endpointId, _ => Interlocked.Increment(ref _count));
        return true;
    }

    private bool EnablePair(out string error)
    {
        var (ok, _, endpointB, association, err) = MidiServices.CreateLoopbackPair(
            Config.Name, $"{Config.Name} (GLoop interno)", $"gloop-{Config.Id}-a", $"gloop-{Config.Id}-b");
        error = err;
        if (!ok) return false;

        _association = association;
        _usingPair = true;
        MidiEndpointConnection? conn = null;
        conn = MidiServices.Open(_session, endpointB, words =>
        {
            Interlocked.Increment(ref _count);
            // Eco: lo que un programa envió al lado A vuelve a salir por A.
            var c = conn;
            if (c is not null && State == CableState.On) MidiServices.Send(c, words);
        });
        _connection = conn;
        if (conn is null)
        {
            MidiServices.RemoveLoopbackPair(association);
            _association = Guid.Empty;
            error = "no se pudo abrir el lado interno del cable.";
            return false;
        }
        return true;
    }

    public void Disable(bool muted = false)
    {
        State = muted ? CableState.Muted : CableState.Off; // corta el eco de inmediato
        MidiServices.Close(_session, _connection);
        _connection = null;
        if (_association != Guid.Empty)
        {
            if (_usingPair) MidiServices.RemoveLoopbackPair(_association);
            else MidiServices.RemoveBasicLoopback(_association);
            _association = Guid.Empty;
            Config.LastAssociationId = null;
        }
        Rate = 0;
    }

    /// <summary>Se llama cada <paramref name="seconds"/> desde la interfaz.</summary>
    public void Tick(double seconds)
    {
        long now = Interlocked.Read(ref _count);
        long delta = now - _lastCount;
        _lastCount = now;
        Rate = delta / seconds;
        HadActivity = delta > 0;
    }

    public void Dispose() => Disable();
}
