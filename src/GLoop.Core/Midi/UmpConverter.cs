namespace GLoop.Core.Midi;

/// <summary>
/// Conversión entre paquetes UMP (lo que usa Windows MIDI Services internamente)
/// y mensajes MIDI 1.0 en bytes (lo que viaja por RTP-MIDI).
/// </summary>
public sealed class UmpToMidi1Converter
{
    private readonly List<byte> _sysex = new();

    /// <summary>
    /// Convierte un paquete UMP. Devuelve null si el paquete no produce un mensaje
    /// MIDI 1.0 completo (p. ej. un trozo intermedio de SysEx o un tipo no soportado).
    /// </summary>
    public byte[]? Convert(ReadOnlySpan<uint> words)
    {
        if (words.Length == 0) return null;
        uint w0 = words[0];
        int mt = (int)(w0 >> 28);

        switch (mt)
        {
            case 0x1: // sistema (común y tiempo real)
            {
                byte status = (byte)(w0 >> 16);
                int len = MidiMessageReader.DataLength(status);
                if (len < 0) return null;
                var msg = new byte[1 + len];
                msg[0] = status;
                if (len >= 1) msg[1] = (byte)((w0 >> 8) & 0x7F);
                if (len >= 2) msg[2] = (byte)(w0 & 0x7F);
                return msg;
            }
            case 0x2: // MIDI 1.0 channel voice
            {
                byte status = (byte)(w0 >> 16);
                if (status < 0x80 || status >= 0xF0) return null;
                int len = MidiMessageReader.DataLength(status);
                var msg = new byte[1 + len];
                msg[0] = status;
                msg[1] = (byte)((w0 >> 8) & 0x7F);
                if (len == 2) msg[2] = (byte)(w0 & 0x7F);
                return msg;
            }
            case 0x3: // SysEx de 7 bits (64 bits)
            {
                if (words.Length < 2) return null;
                uint w1 = words[1];
                int kind = (int)((w0 >> 20) & 0xF);
                int count = Math.Min(6, (int)((w0 >> 16) & 0xF));
                Span<byte> data = stackalloc byte[6]
                {
                    (byte)(w0 >> 8), (byte)w0,
                    (byte)(w1 >> 24), (byte)(w1 >> 16), (byte)(w1 >> 8), (byte)w1,
                };

                if (kind is 0 or 1) _sysex.Clear(); // completo o inicio
                if (kind is 0 or 1) _sysex.Add(0xF0);
                for (int i = 0; i < count; i++) _sysex.Add((byte)(data[i] & 0x7F));

                if (kind is 0 or 3) // completo o final
                {
                    if (_sysex.Count == 0 || _sysex[0] != 0xF0) { _sysex.Clear(); return null; }
                    _sysex.Add(0xF7);
                    var result = _sysex.ToArray();
                    _sysex.Clear();
                    return result;
                }
                return null;
            }
            case 0x4: // MIDI 2.0 channel voice -> se reduce a MIDI 1.0
            {
                if (words.Length < 2) return null;
                uint w1 = words[1];
                int opcode = (int)((w0 >> 20) & 0xF);
                byte channel = (byte)((w0 >> 16) & 0xF);
                byte index = (byte)((w0 >> 8) & 0x7F);
                switch (opcode)
                {
                    case 0x8:
                        return new byte[] { (byte)(0x80 | channel), index, (byte)(w1 >> 25) };
                    case 0x9:
                    {
                        byte vel = (byte)(w1 >> 25);
                        if (vel == 0) vel = 1; // en MIDI 2.0 velocidad 0 sigue siendo note on
                        return new byte[] { (byte)(0x90 | channel), index, vel };
                    }
                    case 0xA:
                        return new byte[] { (byte)(0xA0 | channel), index, (byte)(w1 >> 25) };
                    case 0xB:
                        return new byte[] { (byte)(0xB0 | channel), index, (byte)(w1 >> 25) };
                    case 0xC:
                        return new byte[] { (byte)(0xC0 | channel), (byte)((w1 >> 24) & 0x7F) };
                    case 0xD:
                        return new byte[] { (byte)(0xD0 | channel), (byte)(w1 >> 25) };
                    case 0xE:
                    {
                        int bend = (int)(w1 >> 18); // 14 bits
                        return new byte[] { (byte)(0xE0 | channel), (byte)(bend & 0x7F), (byte)((bend >> 7) & 0x7F) };
                    }
                    default:
                        return null;
                }
            }
            default:
                return null; // utilidades, flex data, stream, etc.
        }
    }
}

public static class Midi1ToUmp
{
    /// <summary>Convierte un mensaje MIDI 1.0 completo a uno o más paquetes UMP (grupo 0).</summary>
    public static List<uint[]> Convert(ReadOnlySpan<byte> msg, int group = 0)
    {
        var packets = new List<uint[]>();
        if (msg.Length == 0) return packets;
        byte status = msg[0];
        uint g = (uint)(group & 0xF) << 24;

        if (status == 0xF0)
        {
            // Quitar F0 inicial y F7 final; repartir en trozos de 6 bytes.
            int start = 1;
            int end = msg.Length;
            if (end > start && msg[end - 1] == 0xF7) end--;
            int total = end - start;
            int chunks = Math.Max(1, (total + 5) / 6);
            Span<byte> d = stackalloc byte[6];
            for (int c = 0; c < chunks; c++)
            {
                int offset = start + c * 6;
                int count = Math.Min(6, end - offset);
                if (count < 0) count = 0;
                uint kind = chunks == 1 ? 0u : c == 0 ? 1u : c == chunks - 1 ? 3u : 2u;
                d.Clear();
                for (int i = 0; i < count; i++) d[i] = (byte)(msg[offset + i] & 0x7F);
                uint w0 = (0x3u << 28) | g | (kind << 20) | ((uint)count << 16) | ((uint)d[0] << 8) | d[1];
                uint w1 = ((uint)d[2] << 24) | ((uint)d[3] << 16) | ((uint)d[4] << 8) | d[5];
                packets.Add(new[] { w0, w1 });
            }
            return packets;
        }

        byte d1 = msg.Length > 1 ? (byte)(msg[1] & 0x7F) : (byte)0;
        byte d2 = msg.Length > 2 ? (byte)(msg[2] & 0x7F) : (byte)0;
        uint mt = status >= 0xF0 ? 0x1u : 0x2u;
        packets.Add(new[] { (mt << 28) | g | ((uint)status << 16) | ((uint)d1 << 8) | d2 });
        return packets;
    }
}
