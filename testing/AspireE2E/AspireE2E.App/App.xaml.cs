using Refit;

namespace AspireE2E.App;

public partial class App : Application
{
	public App()
	{
		this.InitializeComponent();
	}

	protected Window? MainWindow { get; private set; }
	protected IHost? Host { get; private set; }

	// async void: the framework's launch handler. Its whole body is in the try below, so nothing escapes it.
	protected override async void OnLaunched(LaunchActivatedEventArgs args)
	{
		try
		{
			var builder = this.CreateBuilder(args)
				.Configure(host => DebugEnvironment(host)
					.UseLogging(configure: (context, logBuilder) =>
					{
						logBuilder
							.SetMinimumLevel(LogLevel.Information)
							.CoreLogLevel(LogLevel.Warning);
						if (OperatingSystem.IsIOS())
						{
							// Polly logs a timed-out attempt with its exception: one entry of more than
							// 16 KB. Under `simctl launch --console` (the iOS head's `dotnet run`) an entry that size fills the
							// console FIFO, simctl stops reading it and the app blocks on its next log write, forever.
							logBuilder.AddFilter("Polly", LogLevel.None);
						}
					}, enableUnoLogging: true)
					.UseConfiguration(configure: configBuilder => configBuilder.EmbeddedSource<App>())
					.UseSerialization()
					// The feature under test: discovery, resilience, telemetry and, on a head that cannot reach the host, the relay.
					.UseAspire()
					.UseHttp((context, services) =>
					{
						// Chained into every Uno.Extensions client: tags each request with the head and the test that made it.
						services.AddTransient<DelegatingHandler, E2EHeaderHandler>();
						services.AddTransient<E2EHeaderHandler>();
						services.AddKiotaClient<WeatherServiceClient>(context, name: "KiotaApi");
						services.AddRefitClient<IProbeRefitApi>(context, name: "RefitApi");
						services.AddClient<ITypedApi, TypedApi>(context, name: "TypedApi");
						// Plain IHttpClientFactory clients, without Uno.Extensions.Http.
						services.AddHttpClient("raw", client => client.BaseAddress = new Uri("https+http://api"))
							.AddHttpMessageHandler<E2EHeaderHandler>();
						services.AddHttpClient("raw-http", client => client.BaseAddress = new Uri("http://api"))
							.AddHttpMessageHandler<E2EHeaderHandler>();
						// No resilience handler and no client timeout: only the relay's own limits apply.
						services.AddHttpClient("slow", client =>
							{
								client.BaseAddress = new Uri("https+http://api");
								client.Timeout = Timeout.InfiniteTimeSpan;
							})
							.RemoveAllResilienceHandlers()
							.AddHttpMessageHandler<E2EHeaderHandler>();
					}));
			MainWindow = builder.Window;
			Host = builder.Build();

			MainWindow.Content = new MainPage();
			MainWindow.Activate();

			await Host.StartAsync();
			_ = Probe.RunForeverAsync(Host);
		}
		catch (Exception exception)
		{
			// The test script fails at once on this line, and the head ends with an error rather than run without its probe.
			Console.WriteLine($"E2E|STARTUP|FAIL|{exception}");
			Console.Out.Flush();
			Environment.Exit(1);
		}
	}

	// A desktop head runs in the environment the AppHost passes (DOTNET_ENVIRONMENT), which the test script checks. An
	// Android head has no process environment, and the AppHost does not write that variable into the app: as the Uno
	// template does for every head, its Debug build sets Development itself.
	private static IHostBuilder DebugEnvironment(IHostBuilder host)
	{
#if DEBUG
		if (OperatingSystem.IsAndroid())
		{
			return host.UseEnvironment(Environments.Development);
		}
#endif
		return host;
	}
}
