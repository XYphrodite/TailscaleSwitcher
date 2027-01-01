using Photino.Blazor;

namespace TailscaleSwitcher.Photino;

internal static class Program
{
    internal static Action<bool>? CheckComplete { get; private set; }

    [STAThread]
    private static int Main(string[] args)
    {
        var builder = PhotinoBlazorAppBuilder.CreateDefault([]);
        builder.RootComponents.Add<App>("#app");
        var app = builder.Build();
        app.MainWindow.SetTitle("TailscaleSwitcher").SetSize(860, 670).Center().SetDevToolsEnabled(false);
        var result = 0;
        if (args is ["--check-ui"])
        {
            result = 1;
            CheckComplete = ok =>
            {
                Console.WriteLine(ok ? "UI rendered" : "UI check failed");
                result = ok ? 0 : 1;
                app.MainWindow.Close();
            };
        }
        app.Run();
        return result;
    }
}
