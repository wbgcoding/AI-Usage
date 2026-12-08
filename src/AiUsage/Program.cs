using AiUsage.Services;
using AiUsage.Storage;

namespace AiUsage;

/// <summary>The program's entry point. <c>--status</c> only prints the last status file, so it is answered
/// here, before the WPF application (resources, themes, windows) is created at all; every other start
/// hands over to <see cref="App"/> as the generated entry point would.</summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Headless and before everything else on purpose: no log service, no data cleanup, no
        // single-instance check, so it answers while the widget runs and when it does not.
        if (StatusCommand.IsRequested(args))
            return StatusCommand.Run(args, AppPaths.StatusDataDirectory, DateTimeOffset.Now, StatusCommand.OpenOutput());

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
