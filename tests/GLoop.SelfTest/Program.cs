// Autoprueba del núcleo: dos sesiones RTP-MIDI en la misma máquina se conectan,
// intercambian notas, controladores y SysEx (incluido uno largo segmentado),
// se prueba la conversión UMP y el descubrimiento Bonjour.
using System.Collections.Concurrent;
using System.Net;
using GLoop.Core.Mdns;
using GLoop.Core.Midi;
using GLoop.Core.RtpMidi;

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "OK   " : "FALLA")} {what}");
    if (!ok) failures++;
}
static string Hex(byte[] b) => Convert.ToHexString(b);

// ---------------------------------------------------------------- UMP
{
    var conv = new UmpToMidi1Converter();
    foreach (var msg in new[]
    {
        new byte[] { 0x93, 60, 100 }, new byte[] { 0xB0, 7, 127 }, new byte[] { 0xC5, 12 },
        new byte[] { 0xE0, 0x00, 0x40 }, new byte[] { 0xF8 }, new byte[] { 0xF2, 0x10, 0x20 },
        new byte[] { 0xF0, 0x7E, 0x7F, 0x06, 0x01, 0xF7 },
        Enumerable.Range(0, 40).Select(i => (byte)i).Prepend((byte)0xF0).Append((byte)0xF7).ToArray(),
    })
    {
        byte[]? back = null;
        foreach (var p in Midi1ToUmp.Convert(msg)) back = conv.Convert(p) ?? back;
        Check(back is not null && back.SequenceEqual(msg), $"UMP ida y vuelta {Hex(msg)[..Math.Min(16, Hex(msg).Length)]}…");
    }
    // MIDI 2.0 note on (vel 0xFFFF) -> MIDI 1.0 vel 127
    var m2 = conv.Convert(new uint[] { 0x40923C00, 0xFFFF0000 });
    Check(m2 is not null && Hex(m2) == "923C7F", "UMP MIDI 2.0 note on -> MIDI 1.0");
}

// ---------------------------------------------------------------- lista de comandos
{
    // Running status + realtime intercalado + delta times de varios bytes
    var list = new byte[] { 0x90, 60, 100, 0x81, 0x00, 62, 90, 0x00, 0xF8, 0x00, 64, 80 };
    var msgs = RtpMidiSession.ParseCommandList(list, false, false, null);
    Check(msgs.Count == 4 && Hex(msgs[1]) == "903E5A" && Hex(msgs[2]) == "F8" && Hex(msgs[3]) == "904050",
        "Parser: running status, delta multibyte y tiempo real");
}

// ---------------------------------------------------------------- sesiones
var a = new RtpMidiSession("Prueba A", 15004);
var b = new RtpMidiSession("Prueba B", 15006);
var receivedByA = new BlockingCollection<byte[]>();
var receivedByB = new BlockingCollection<byte[]>();
var joinedA = new TaskCompletionSource<RtpMidiParticipant>();
a.ParticipantJoined += p => joinedA.TrySetResult(p);
a.MidiReceived += (_, m) => receivedByA.Add(m);
b.MidiReceived += (_, m) => receivedByB.Add(m);
var leftA = new TaskCompletionSource<string>();
a.ParticipantLeft += (_, why) => leftA.TrySetResult(why);
a.Start(); b.Start();

bool invited = await b.InviteAsync(new IPEndPoint(IPAddress.Loopback, 15004));
Check(invited, "Invitación B -> A aceptada");
var pa = await joinedA.Task.WaitAsync(TimeSpan.FromSeconds(3));
Check(pa.Name == "Prueba B", $"A ve a \"{pa.Name}\"");

b.Send(new byte[] { 0x90, 60, 100 }, new byte[] { 0x80, 60, 0 });
Check(receivedByA.TryTake(out var m1, 2000) && Hex(m1) == "903C64", "Note on B -> A");
Check(receivedByA.TryTake(out var m2b, 2000) && Hex(m2b) == "803C00", "Note off B -> A (mismo paquete)");

a.Send(new byte[] { 0xB2, 74, 33 });
Check(receivedByB.TryTake(out var m3, 2000) && Hex(m3) == "B24A21", "CC A -> B");

var bigSysex = new byte[10_000];
bigSysex[0] = 0xF0; bigSysex[^1] = 0xF7;
for (int i = 1; i < bigSysex.Length - 1; i++) bigSysex[i] = (byte)(i % 128);
a.Send(bigSysex);
Check(receivedByB.TryTake(out var m4, 3000) && m4.SequenceEqual(bigSysex), "SysEx de 10 000 bytes segmentado A -> B");

await Task.Delay(2000); // deja correr la sincronización de reloj
var pb = b.Participants.FirstOrDefault();
Check(pb is not null && pb.LatencyMs >= 0 && pb.LatencyMs < 50, $"Sincronización de reloj (latencia {pb?.LatencyMs:0.00} ms)");

b.Dispose();
var why = await leftA.Task.WaitAsync(TimeSpan.FromSeconds(3));
Check(a.Participants.Count == 0, $"Desconexión detectada por A ({why})");
a.Dispose();

// ---------------------------------------------------------------- Bonjour
using (var adv = new AppleMidiDiscovery())
using (var browser = new AppleMidiDiscovery())
{
    var found = new TaskCompletionSource<DiscoveredSession>();
    browser.SessionFound += s => { if (s.InstanceName == "Sesión de prueba") found.TrySetResult(s); };
    bool started = adv.Start() & browser.Start();
    if (!started || !AppleMidiDiscovery.LocalAddresses().Any())
    {
        Console.WriteLine("SALTO Bonjour: sin interfaz de red multicast en este entorno");
    }
    else
    {
        adv.Advertise("Sesión de prueba", 5004);
        await Task.Delay(300);
        browser.Browse();
        try
        {
            var s = await found.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(s.Port == 5004 && s.Addresses.Count > 0, $"Bonjour encontró \"{s.InstanceName}\" en {s.EndPoint}");
        }
        catch (TimeoutException)
        {
            // Algunas redes (y servidores de CI) bloquean multicast: no se cuenta como falla.
            Console.WriteLine("AVISO Bonjour: no llegó la respuesta (¿multicast bloqueado en esta red?)");
        }
    }
}

Console.WriteLine(failures == 0 ? "\nTodo bien." : $"\n{failures} fallas.");
return failures == 0 ? 0 : 1;
