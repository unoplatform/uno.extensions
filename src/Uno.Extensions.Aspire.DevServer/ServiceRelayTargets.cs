namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// The services a head may call through the dev server: each placeholder origin the app was given, with the address it
/// stands for on the AppHost's machine.
/// </summary>
/// <remarks>
/// Uno.Extensions.Aspire.Hosting compiles this file too, and writes the targets with it.
/// </remarks>
/// <param name="Services">
/// From a placeholder origin, such as <c>https://api-https-0.uno-relay.invalid</c>, to the address of the endpoint, such as
/// <c>https://localhost:7123</c>.
/// </param>
internal sealed record ServiceRelayTargets(Dictionary<string, string> Services);
