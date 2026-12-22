using Uno.UI.Hosting;

namespace Uno.Extensions.RuntimeTests;

public class Program
{
    public static async Task Main(string[] args)
    {
        // The host loads the JavaScript exports before the application starts. Calling
        // Application.Start directly skips that step and the app fails at start-up.
        var host = UnoPlatformHostBuilder.Create()
            .App(() => new App())
            .UseWebAssembly()
            .Build();

        await host.RunAsync();
    }
}
