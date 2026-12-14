namespace DoushaMediaEditor.Tests;

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Directory = Path.Combine(Path.GetTempPath(), "dme-test-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Directory);
    }

    public string Directory { get; }

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
