namespace BenosMediaServer.Tray;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (RuntimeSelection.TryRelaunch(args)) return;
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApplicationContext(args.Contains("--background")));
    }
}
