using System.Diagnostics;

static partial class Setup
{
    public static void ShowStartError(Exception e) => Console.Error.WriteLine(
        "PC Temps couldn't start. It may already be running, or another program may be using port 8085.\n" + e.Message);

    /// <summary>Opens a link in the default browser. The server already runs as the normal user.</summary>
    public static void OpenAsUser(string target)
    {
        try { Desktop.Start("xdg-open", target)?.Dispose(); }
        catch (Exception e) { Console.Error.WriteLine($"Couldn't open {target}: {e.Message}"); }
    }
}

static class Desktop
{
    public static Process? Start(string file, params string[] args) => Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = false });

    /// <summary>Full path of a program in PATH, or null when it isn't installed.</summary>
    public static string? Find(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d, program)).FirstOrDefault(File.Exists);
}
