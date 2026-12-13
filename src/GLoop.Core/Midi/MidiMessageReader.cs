namespace GLoop.Core.Midi;

/// <summary>
/// Utilidades para leer mensajes MIDI 1.0 desde un flujo de bytes
/// (con running status, SysEx y mensajes de tiempo real).
/// </summary>
public static class MidiMessageReader
{
    /// <summary>Cantidad de bytes de datos que siguen a un byte de estado (‑1 = SysEx).</summary>
    public static int DataLength(byte status)
    {
        if (status < 0x80) return 0;
        if (status < 0xF0)
        {
            return (status & 0xF0) switch
            {
                0xC0 or 0xD0 => 1,
                _ => 2,
            };
        }
        return status switch
        {
            0xF0 => -1,          // SysEx: hasta F7
            0xF1 or 0xF3 => 1,   // MTC quarter frame, song select
            0xF2 => 2,           // song position
            _ => 0,              // F4..F7, F6 tune request, F8..FF tiempo real
        };
    }

    public static bool IsRealtime(byte status) => status >= 0xF8;
}
