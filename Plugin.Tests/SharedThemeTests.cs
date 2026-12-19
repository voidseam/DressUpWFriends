using DressUpWFriends.Plugin.Windows;

namespace DressUpWFriends.Plugin.Tests;

public sealed class SharedThemeTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("umo-tests").FullName;

    public void Dispose() => Directory.Delete(folder, true);

    private void Save(string plugin, string text, int hour)
    {
        var file = Path.Combine(folder, plugin + ".json");
        File.WriteAllText(file, text);
        File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 1, hour, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void Starts_with_the_default_theme_when_there_is_nothing_to_copy()
    {
        Assert.Equal("Cyberpunk", SharedTheme.Find(null));
        Assert.Equal("Cyberpunk", SharedTheme.Find(Path.Combine(folder, "missing")));
        Assert.Equal("Cyberpunk", SharedTheme.Find(folder));
    }

    [Fact]
    public void Takes_the_most_recent_theme_that_is_not_the_default()
    {
        Save("DressUpWFriends", """{"ThemeName":"Ocean"}""", 1);
        Save("AutoCutsceneVoice", """{"$type":"X","Version":1,"ThemeName":"pastel pink"}""", 2);
        Save("RepoCleaner", """{"ThemeName":"Cyberpunk"}""", 3);
        Save("SomeoneElse", """{"ThemeName":"Forest"}""", 4);
        Assert.Equal("Pastel Pink", SharedTheme.Find(folder));
    }

    [Fact]
    public void Skips_files_it_does_not_understand()
    {
        Save("DressUpWFriends", """{"ThemeName":"Crimson"}""", 1);
        Save("AutoCutsceneVoice", "{ broken", 2);
        Save("RepoCleaner", """{"ThemeName":5}""", 3);
        Assert.Equal("Crimson", SharedTheme.Find(folder));
        Save("RepoCleaner", "[]", 4);
        Save("AutoCutsceneVoice", """{"ThemeName":"Does not exist"}""", 5);
        Assert.Equal("Crimson", SharedTheme.Find(folder));
    }
}
