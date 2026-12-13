using GLoop.App.Midi;
using GLoop.App.UI;

namespace GLoop.App;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        // Una sola copia a la vez (dos copias pelearían por los mismos puertos).
        using var mutex = new Mutex(initiallyOwned: true, "GLoop.SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("GLoop ya está abierto: búscalo en la bandeja del sistema, junto al reloj.",
                "GLoop", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        ApplicationConfiguration.Initialize();

        var backend = MidiBackends.Detect(out var error);
        if (backend is null)
        {
            MessageBox.Show(error, "GLoop", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }

        var settings = AppSettings.Load();
        using var app = new AppController(settings, backend);
        Application.Run(new TrayContext(app));
        return 0;
    }
}
