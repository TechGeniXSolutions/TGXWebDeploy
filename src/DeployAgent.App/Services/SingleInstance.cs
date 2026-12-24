using System.IO;

namespace DeployAgent.App.Services;

/// <summary>Makes sure that only one copy of the app uses a data folder. Windows releases the file if the app crashes.</summary>
public sealed class SingleInstance : IDisposable
{
    private readonly FileStream _file;

    private SingleInstance(FileStream file) => _file = file;

    /// <summary>Returns null when another copy is running.</summary>
    public static SingleInstance? TryAcquire(string dataFolder)
    {
        try
        {
            return new SingleInstance(new FileStream(Path.Combine(dataFolder, "running.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void Dispose() => _file.Dispose();
}
