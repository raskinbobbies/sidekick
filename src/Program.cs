using System;
using System.Threading;
using System.Windows;
using System.IO;
using System.Text.Json;

namespace Sidekick;

internal sealed record Preferences(string Primary = "F8", string Discard = "None", bool Escape = false,
    bool Clickable = true, int Display = 0, int Corner = 0, int X = 20, int Y = 20, bool GameInput = true)
{
    private static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Sidekick", "controls.json");
    public static Preferences Read()
    {
        try { return JsonSerializer.Deserialize<Preferences>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }
    public bool Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(this));
            File.Move(FilePath + ".tmp", FilePath, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (args.Length == 1 && args[0] == "--check") return Checks.Run();
        if (args.Length == 1 && args[0] == "--check-sidebar") return Checks.ReadSidebar();
        if (args.Length == 1 && args[0] == "--test-switch-and-back") return Checks.ReadSidebar(true);
        using var wake = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Sidekick.Show.0");
        using var single = new Mutex(true, @"Local\Sidekick.DryRun.0", out var first);
        if (!first)
        {
            wake.Set();
            return 0;
        }
        var window = new MainWindow();
        app.MainWindow = window;
        var watch = ThreadPool.RegisterWaitForSingleObject(wake, (_, _) => app.Dispatcher.InvokeAsync(window.OpenSettings),
            null, Timeout.Infinite, false);
        bool resume = args.Length == 1 && args[0] is "--resume-overlay" or "--resume-with-helper";
        if (resume) window.ResumeOverlay();
        if (resume && args[0] == "--resume-with-helper") app.Dispatcher.InvokeAsync(window.ToggleHelper);
        int result = resume ? app.Run() : app.Run(window);
        watch.Unregister(null);
        return result;
    }
}
