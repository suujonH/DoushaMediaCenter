namespace DoushaMediaEditor.Tests;

public sealed class EditorSettingsTests
{
    [Fact]
    public void Settings_round_trip_and_create_the_directory()
    {
        using var t = new TempDirectory();
        var path = Path.Combine(t.Directory, "sub", "settings.json");
        var file = new SettingsFile<EditorSettings>(path);
        file.Value.Edit.LtxSeed = 7;
        file.Value.Edit.LtxPrompt = "x";
        file.Value.WorkingDirectory = t.Directory;
        file.Save();

        var again = new SettingsFile<EditorSettings>(path);
        Assert.Equal(7, again.Value.Edit.LtxSeed);
        Assert.Equal("x", again.Value.Edit.LtxPrompt);
        Assert.Equal(t.Directory, again.Value.WorkingDirectory);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Unreadable_file_gives_defaults()
    {
        using var t = new TempDirectory();
        var path = Path.Combine(t.Directory, "settings.json");
        File.WriteAllText(path, "{ not json");
        var file = new SettingsFile<EditorSettings>(path);
        Assert.Equal("python", file.Value.Edit.Python);
    }

    [Fact]
    public void Missing_file_gives_defaults()
    {
        using var t = new TempDirectory();
        var file = new SettingsFile<EditorSettings>(Path.Combine(t.Directory, "none.json"));
        Assert.Equal("python", file.Value.Edit.Python);
        Assert.Null(file.Value.WorkingDirectory);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_working_directory_uses_the_default(string? value)
    {
        var s = new EditorSettings { WorkingDirectory = value };
        Assert.Equal(EditorPaths.DefaultWorkingDirectory, s.EffectiveWorkingDirectory);
    }

    [Fact]
    public void Relative_working_directory_becomes_a_full_path()
    {
        var s = new EditorSettings { WorkingDirectory = "some-rel-dir" };
        Assert.True(Path.IsPathRooted(s.EffectiveWorkingDirectory));
        Assert.EndsWith("some-rel-dir", s.EffectiveWorkingDirectory);
    }
}
