using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using Microsoft.Win32;

/// <summary>First-run and portable-mode helpers.</summary>
static class Setup
{
    /// <summary>Creates appsettings.json from the example, with a random private ntfy topic.
    /// Returns true on that first run.</summary>
    public static bool EnsureSettings(string root)
    {
        var target = Path.Combine(root, "appsettings.json");
        var example = Path.Combine(root, "appsettings.example.json");
        if (File.Exists(target) || !File.Exists(example)) return false;

        var node = JsonNode.Parse(File.ReadAllText(example))!;
        node["Alerts"]!["Ntfy"]!["Topic"] = SettingsApi.NewTopic();
        File.WriteAllText(target, node.ToJsonString(new() { WriteIndented = true }));
        return true;
    }

    // Official PawnIO 2.2.0 installer. The hash is the one published by both GitHub and winget;
    // when updating the version, update the hash with it.
    const string PawnIoUrl = "https://github.com/namazso/PawnIO.Setup/releases/download/2.2.0/PawnIO_setup.exe";
    const string PawnIoSha256 = "1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032";

    /// <summary>CPU temperatures need the PawnIO driver (2.0 or newer). Offers to install it if missing.</summary>
    public static void OfferPawnIo()
    {
        if (!Environment.UserInteractive || !Environment.IsPrivilegedProcess || HasPawnIo()) return;
        var answer = MessageBox.Show(
            "CPU temperatures need PawnIO, a free hardware-access driver that is missing or outdated on this PC.\n\n" +
            "Download it from its official GitHub page and install it now? It takes a few seconds, " +
            "and PC Temps opens when it's done.",
            "PC Temps", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;

        try
        {
            if (InstallPawnIo())
                MessageBox.Show("PawnIO is installed. If CPU temperature doesn't appear, restart Windows.",
                    "PC Temps", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception e)
        {
            if (MessageBox.Show($"PawnIO couldn't be installed: {e.Message}\n\nOpen pawnio.eu to install it yourself?",
                    "PC Temps", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                OpenAsUser("https://pawnio.eu/");
        }
    }

    static bool HasPawnIo()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var app = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            if (Version.TryParse(app?.GetValue("DisplayVersion") as string, out var v)) return v.Major >= 2;
        }
        using var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
        return service != null;
    }

    /// <summary>Returns true when Windows needs a restart to finish.</summary>
    static bool InstallPawnIo()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        var bytes = http.GetByteArrayAsync(PawnIoUrl).GetAwaiter().GetResult();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != PawnIoSha256)
            throw new InvalidOperationException("the downloaded file doesn't match the official one, so it wasn't run.");

        // Program Files rather than Temp: only admins can write there, so the checked file can't be swapped.
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), $"PC Temps Setup {Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var exe = Path.Combine(dir, "PawnIO_setup.exe");
            File.WriteAllBytes(exe, bytes);
            using var p = Process.Start(new ProcessStartInfo(exe, "-install -silent") { UseShellExecute = false })!;
            p.WaitForExit();
            return p.ExitCode switch
            {
                0 => false,
                3010 => true, // installed, restart required
                var code => throw new InvalidOperationException($"the installer returned error {code}.")
            };
        }
        finally { try { Directory.Delete(dir, true); } catch { /* left behind, harmless */ } }
    }

    public static void ShowStartError(Exception e) => MessageBox.Show(
        "PC Temps couldn't start. It may already be running, or another program may be using port 8085.\n\n" + e.Message,
        "PC Temps", MessageBoxButtons.OK, MessageBoxIcon.Error);

    /// <summary>The app runs as admin; going through Explorer opens the target as the normal user instead.</summary>
    public static void OpenAsUser(string target) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = false });
}
