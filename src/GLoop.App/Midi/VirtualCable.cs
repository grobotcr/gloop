namespace GLoop.App.Midi;

public enum CableState { Off, On, Muted, Error }

/// <summary>
/// Un cable MIDI virtual al estilo LoopBe1: lo que un programa envía a este
/// puerto lo reciben todos los programas que lo tengan abierto como entrada.
/// GLoop publica el puerto y devuelve por él todo lo que llega (eco), así que
/// además puede medir la actividad y cortar los bucles.
/// </summary>
internal sealed class VirtualCable : IDisposable
{
    private readonly IMidiBackend _backend;
    private IMidiPort? _port;
    private long _count;
    private long _lastCount;

    public VirtualCable(IMidiBackend backend, CableConfig config)
    {
        _backend = backend;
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

        // Si quedó vivo de una ejecución anterior (solo pasa con Windows MIDI Services), se borra.
        if (Config.LastAssociationId is Guid old && _backend is WindowsMidiServicesBackend)
            WindowsMidiServicesBackend.RemoveLeftover(old);
        Config.LastAssociationId = null;

        try
        {
            IMidiPort? self = null;
            self = _backend.CreatePort(Config.Name, Config.Id, msg =>
            {
                Interlocked.Increment(ref _count);
                if (State == CableState.On) self?.Send(msg); // eco: sale por el mismo puerto
            });
            _port = self;
        }
        catch (MidiBackendException ex)
        {
            State = CableState.Error;
            Error = $"No se pudo crear \"{Config.Name}\": {ex.Message}";
            return false;
        }

        if (_port is WindowsMidiServicesBackend.Port wp) Config.LastAssociationId = wp.Association;
        State = CableState.On;
        Error = null;
        return true;
    }

    public void Disable(bool muted = false)
    {
        State = muted ? CableState.Muted : CableState.Off; // corta el eco de inmediato
        _port?.Dispose();
        _port = null;
        Config.LastAssociationId = null;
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
