namespace Nikkiward.Features.Automation;

internal sealed record MaaNikkiWebEndpoint(int Port)
{
    internal Uri Address => new($"http://127.0.0.1:{Port}/");
}

/// <summary>
/// Finds the web service of the MaaNikki the user linked. A port counts only when Windows names a
/// process of that program as its listener; what a service says about itself is never asked, because
/// other programs built on the same client use the same default port.
/// </summary>
internal static class MaaNikkiProbe
{
    internal const int PortAttempts = 10;

    /// <summary>
    /// MaaNikki listens on its configured port, or on one of the next nine when that port is taken.
    /// </summary>
    /// <param name="owns">Whether a process runs the linked program.</param>
    internal static MaaNikkiWebEndpoint? Find(
        int firstPort,
        Func<int, bool> owns,
        Func<(int Port, int ProcessId)[]>? listeners = null)
    {
        foreach (var (port, process) in (listeners ?? LocalProcesses.Listeners)()
                     .Where(item => item.Port >= firstPort && item.Port < firstPort + PortAttempts)
                     .OrderBy(item => item.Port))
            if (owns(process)) return new(port);
        return null;
    }

    /// <summary>
    /// A process runs the linked program when its file is the linked file, or a file of the same name
    /// with the content the user confirmed (the same file reached through another path). Windows hides
    /// the file of a process with rights above ours; no process at our level can hide its own, so there
    /// the name decides.
    /// </summary>
    internal static bool Owns(
        string executablePath,
        Func<string, bool> sameContent,
        string? imagePath,
        string? processName) => imagePath is null
            ? string.Equals(processName, Path.GetFileNameWithoutExtension(executablePath), StringComparison.OrdinalIgnoreCase)
            : string.Equals(imagePath, executablePath, StringComparison.OrdinalIgnoreCase) ||
              (string.Equals(Path.GetFileName(imagePath), Path.GetFileName(executablePath), StringComparison.OrdinalIgnoreCase) &&
               sameContent(imagePath));
}
