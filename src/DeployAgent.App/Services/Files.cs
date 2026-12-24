using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace DeployAgent.App.Services;

public interface IFilePicker
{
    /// <summary>Returns the chosen path, or null when the user cancels.</summary>
    string? PickSaveFile(string title, string fileName, string filter);

    /// <summary>Returns the chosen path, or null when the user cancels.</summary>
    string? PickOpenFile(string title, string filter);

    /// <summary>Returns the chosen folder, or null when the user cancels.</summary>
    string? PickFolder(string title);
}

public sealed class FilePicker : IFilePicker
{
    public string? PickSaveFile(string title, string fileName, string filter)
    {
        var dialog = new SaveFileDialog { Title = title, FileName = fileName, Filter = filter };
        return dialog.ShowDialog(FrontWindow.Find()) == true ? dialog.FileName : null;
    }

    public string? PickOpenFile(string title, string filter)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = filter };
        return dialog.ShowDialog(FrontWindow.Find()) == true ? dialog.FileName : null;
    }

    public string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        return dialog.ShowDialog(FrontWindow.Find()) == true ? dialog.FolderName : null;
    }
}

public interface ILinkOpener
{
    void Open(string url);
}

public sealed class LinkOpener : ILinkOpener
{
    // Explorer passes the link to the normal browser, which then does not inherit this app's administrator rights.
    public void Open(string url) => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{url}\""))?.Dispose();
}

public interface ITextFileWriter
{
    Task WriteAsync(string path, IReadOnlyList<string> lines);
}

public sealed class TextFileWriter : ITextFileWriter
{
    public Task WriteAsync(string path, IReadOnlyList<string> lines) => File.WriteAllLinesAsync(path, lines);
}
