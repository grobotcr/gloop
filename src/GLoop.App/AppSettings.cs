using System.Text.Json;
using Microsoft.Win32;

namespace GLoop.App;

public sealed class CableConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "GLoop Cable";
    public bool Enabled { get; set; } = true;
    /// <summary>Para borrar un cable que quedó vivo si la app se cerró de golpe.</summary>
    public Guid? LastAssociationId { get; set; }
}

public sealed class NetworkSessionConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = Environment.MachineName;
    public int Port { get; set; } = 5004;
    public bool Enabled { get; set; } = true;
    public bool AcceptInvitations { get; set; } = true;
    /// <summary>Equipos a los que se reconecta automáticamente ("ip:puerto" o nombre Bonjour).</summary>
    public List<string> AutoConnect { get; set; } = new();
    public Guid? LastAssociationId { get; set; }
}

public sealed class AppSettings
{
    public List<CableConfig> Cables { get; set; } = new();
    public List<NetworkSessionConfig> NetworkSessions { get; set; } = new();
    /// <summary>Mensajes por segundo a partir de los cuales se considera que hay un bucle.</summary>
    public int LoopThreshold { get; set; } = 3000;
    public bool BonjourEnabled { get; set; } = true;

    private static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GLoop");
    private static string FilePath => Path.Combine(Folder, "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json);
                if (s is not null) return s;
            }
        }
        catch { /* archivo dañado: se usan valores por defecto */ }

        return new AppSettings
        {
            Cables = { new CableConfig { Name = "GLoop Cable 1" } },
        };
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch { /* sin permisos: se ignora */ }
    }

    // ------------------------------------------------------------ inicio con Windows

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool StartWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("GLoop") is string;
        }
        set
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("GLoop", $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue("GLoop", throwOnMissingValue: false);
        }
    }
}
