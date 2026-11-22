namespace Apportia.Platform.AppImage;

public sealed class AppImageExtractionContext(string appImagePath, string extractedRoot, string tempDir) : IDisposable
{
    public string AppImagePath { get; } = appImagePath;
    public string ExtractedRoot { get; } = extractedRoot;
    public string TempDir { get; } = tempDir;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(TempDir))
                Directory.Delete(TempDir, true);
        }
        catch
        {
            // tmpfs sweeps the leftover on next boot
        }
    }
}
