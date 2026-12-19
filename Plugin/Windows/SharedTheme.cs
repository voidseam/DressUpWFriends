using System.Text.Json;

namespace DressUpWFriends.Plugin.Windows;

// La primera vez que se abre el plugin, empieza con el tema que el jugador ya usa en otro plugin de Ulasp.
// Solo lee el nombre del tema en los ajustes de esos plugins: no escribe nada ni mira los de nadie más.
public static class SharedTheme
{
    private static readonly string[] Plugins = ["AutoCutsceneVoice", "DressUpWFriends", "RepoCleaner", "UlaspModOrganizer"];

    // folder: donde Dalamud guarda los ajustes de todos los plugins.
    public static string Find(string? folder)
    {
        if (folder is null) return ThemePresets.Default.Name;
        var found = Plugins.Select(p => new FileInfo(Path.Combine(folder, p + ".json"))).Where(f => f.Exists)
            .OrderByDescending(f => f.LastWriteTimeUtc).Select(Read).OfType<string>();
        // El de por defecto puede estar guardado sin que nadie lo eligiera: gana el más reciente de los demás.
        return found.FirstOrDefault(name => name != ThemePresets.Default.Name) ?? ThemePresets.Default.Name;
    }

    // null si el archivo no se puede leer o su tema no existe aquí.
    private static string? Read(FileInfo file)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file.FullName));
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("ThemeName", out var theme)
                || theme.ValueKind != JsonValueKind.String) return null;
            var name = theme.GetString();
            return ThemePresets.All.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Name;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
