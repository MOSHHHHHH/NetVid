namespace NetVid;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var instance = new Mutex(true, "NetVid", out var firstInstance);
        if (!firstInstance)
        {
            MessageBox.Show("נטויד כבר פתוחה.", "נטויד – NetVid");
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new MainWindow());
    }
}
