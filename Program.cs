using Avalonia;
using System;
using Velopack;

namespace Corvus;

sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Deve rodar primeiro: trata os eventos de instalação/atualização/desinstalação do Velopack.
        VelopackApp.Build().Run();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
