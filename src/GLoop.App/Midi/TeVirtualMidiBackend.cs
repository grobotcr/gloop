using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace GLoop.App.Midi;

/// <summary>
/// Motor para Windows 10 (y 11 sin Windows MIDI Services): usa el driver virtualMIDI
/// de Tobias Erichsen, el mismo de loopMIDI y rtpMIDI. GLoop no incluye el driver:
/// tiene que estar instalado loopMIDI o rtpMIDI.
/// </summary>
internal sealed class TeVirtualMidiBackend : IMidiBackend
{
    private readonly List<Port> _ports = new();

    public TeVirtualMidiBackend(string driverVersion) => DriverVersion = driverVersion;

    public string DriverVersion { get; }
    public string DisplayName => $"driver virtualMIDI de loopMIDI/rtpMIDI ({DriverVersion})";

    public static bool IsAvailable(out string version)
    {
        version = "";
        try
        {
            ushort major, minor, release, build;
            Native.virtualMIDIGetDriverVersion(out major, out minor, out release, out build);
            if (major == 0 && minor == 0 && release == 0 && build == 0) return false;
            version = $"{major}.{minor}.{release}.{build}";
            return true;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (BadImageFormatException) { return false; }
    }

    public IMidiPort CreatePort(string name, string uniqueId, Action<byte[]> fromApps)
    {
        var port = new Port(name, fromApps);
        lock (_ports) _ports.Add(port);
        return port;
    }

    public void Dispose()
    {
        List<Port> all;
        lock (_ports) { all = _ports.ToList(); _ports.Clear(); }
        foreach (var p in all) p.Dispose();
    }

    // ------------------------------------------------------------------ puerto

    private sealed class Port : IMidiPort
    {
        private readonly Native.MidiDataCallback _callback; // se guarda para que el GC no lo libere
        private readonly Action<byte[]> _fromApps;
        private readonly BlockingCollection<byte[]> _incoming = new(new ConcurrentQueue<byte[]>());
        private readonly Thread _worker;
        private readonly object _sendLock = new();
        private IntPtr _handle;

        public Port(string name, Action<byte[]> fromApps)
        {
            _fromApps = fromApps;
            _callback = OnData;

            _handle = Native.virtualMIDICreatePortEx2(name, _callback, IntPtr.Zero, Native.MaxSysex,
                Native.TE_VM_FLAGS_PARSE_RX | Native.TE_VM_FLAGS_PARSE_TX);
            if (_handle == IntPtr.Zero)
            {
                int code = Marshal.GetLastWin32Error();
                throw new MidiBackendException(code switch
                {
                    183 => "ya existe un puerto MIDI con ese nombre (¿está abierto en loopMIDI o rtpMIDI?).",
                    3 => "el driver virtualMIDI no está instalado. Instala loopMIDI o rtpMIDI.",
                    5 => "el driver virtualMIDI negó el acceso.",
                    1150 or 1306 => "la versión del driver virtualMIDI es muy vieja. Actualiza loopMIDI o rtpMIDI.",
                    _ => $"error del driver virtualMIDI: {new Win32Exception(code).Message} ({code}).",
                });
            }

            // Los mensajes que llegan del driver se procesan en un hilo propio,
            // para no hacer trabajo pesado (ni enviar) dentro de la llamada del driver.
            _worker = new Thread(Worker) { IsBackground = true, Name = $"GLoop virtualMIDI {name}" };
            _worker.Start();
        }

        private void OnData(IntPtr port, IntPtr data, uint length, IntPtr instance)
        {
            if (data == IntPtr.Zero || length == 0) return; // el puerto se cerró
            var bytes = new byte[length];
            Marshal.Copy(data, bytes, 0, (int)length);
            try { _incoming.Add(bytes); } catch (InvalidOperationException) { }
        }

        private void Worker()
        {
            try
            {
                foreach (var msg in _incoming.GetConsumingEnumerable())
                {
                    try { _fromApps(msg); } catch { /* un error en un mensaje no detiene el puerto */ }
                }
            }
            catch (ObjectDisposedException) { }
        }

        public void Send(byte[] message)
        {
            lock (_sendLock)
            {
                if (_handle == IntPtr.Zero || message.Length == 0) return;
                Native.virtualMIDISendData(_handle, message, (uint)message.Length);
            }
        }

        public void Dispose()
        {
            IntPtr h;
            lock (_sendLock) { h = _handle; _handle = IntPtr.Zero; }
            if (h != IntPtr.Zero) Native.virtualMIDIClosePort(h);
            _incoming.CompleteAdding();
        }
    }

    // ------------------------------------------------------------------ API del driver

    private static class Native
    {
        // La DLL la instalan loopMIDI y rtpMIDI en C:\Windows\System32.
        private const string Dll = "teVirtualMIDI64.dll";

        public const uint MaxSysex = 65535;
        public const uint TE_VM_FLAGS_PARSE_RX = 1; // entrega mensajes MIDI completos
        public const uint TE_VM_FLAGS_PARSE_TX = 2; // valida lo que enviamos

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate void MidiDataCallback(IntPtr port, IntPtr midiDataBytes, uint length, IntPtr instance);

        [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true, CallingConvention = CallingConvention.Winapi)]
        public static extern IntPtr virtualMIDICreatePortEx2(string portName, MidiDataCallback callback,
            IntPtr callbackInstance, uint maxSysexLength, uint flags);

        [DllImport(Dll, CallingConvention = CallingConvention.Winapi)]
        public static extern void virtualMIDIClosePort(IntPtr port);

        [DllImport(Dll, SetLastError = true, CallingConvention = CallingConvention.Winapi)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool virtualMIDISendData(IntPtr port, byte[] midiDataBytes, uint length);

        [DllImport(Dll, CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Winapi)]
        public static extern IntPtr virtualMIDIGetDriverVersion(out ushort major, out ushort minor,
            out ushort release, out ushort build);
    }
}
