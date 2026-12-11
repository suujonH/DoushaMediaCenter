using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Tests;

public sealed class WorkingDirectoryTests
{
    [Fact]
    public void DefaultsToTempNextToTheProgram()
    {
        var storage = new StorageSettings();
        Assert.Equal("./temp", storage.WorkingDirectory);
        Assert.Equal(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "temp")), storage.EffectiveWorkingDirectory);
        storage.WorkingDirectory = null;
        Assert.Equal(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "temp")), storage.EffectiveWorkingDirectory);
    }

    [Fact]
    public void FoldersInsideTheProgramAreShownRelative()
    {
        Assert.Equal("./cache/work", StorageSettings.RelativeToApp(Path.Combine(AppContext.BaseDirectory, "cache", "work")));
        Assert.Equal("./temp", StorageSettings.RelativeToApp("./temp"));
        var outside = Path.Combine(Path.GetPathRoot(AppContext.BaseDirectory)!, "elsewhere");
        Assert.Equal(outside, StorageSettings.RelativeToApp(outside));
    }
}
