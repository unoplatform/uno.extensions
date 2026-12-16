using AspireE2E.AppHost;

// The AppHost of the end-to-end test of Uno.Extensions.Aspire: an API that records what it receives, and the heads of
// the probe app that calls it. build/test-scripts/aspire-e2e.py starts it and reads the result from the API.
// See specs/027-aspire-support/spec.md, "End-to-end test".
var builder = DistributedApplication.CreateBuilder(args);

// launchSettings.json files are not checked in to this repository, so the API's endpoints are declared here: on the
// ports the test script chose, or on ports Aspire picks when it gave none.
// CS0618: Aspire 17 prefers AddDotnetProject, of a package Aspire 13 does not have. See the project file on ASPIRE012.
#pragma warning disable CS0618
var api = builder.AddProject<Projects.AspireE2E_Api>("api")
#pragma warning restore CS0618
	.WithHttpEndpoint(port: Port(Settings.ApiHttpPort))
	.WithHttpsEndpoint(port: Port(Settings.ApiHttpsPort));

var app = builder.AddUnoProject("app", "../AspireE2E.App/AspireE2E.App.csproj");

// One head per name in E2E_HEADS. A head added here also needs its target framework in the app's project file.
foreach (var head in (builder.Configuration[Settings.Heads] ?? Settings.DesktopHead).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
{
	switch (head)
	{
		case Settings.DesktopHead:
			WithProbeValues(app.AddDesktop().WithReference(api).WaitFor(api));
			break;
		case Settings.AndroidHead:
			// Calls the API through the dev server relay. Started by the test script once the API answers.
			var android = app.AddAndroidEmulator();
			if (builder.Configuration[Settings.AndroidEmulator] is { Length: > 0 } emulator)
			{
				android.WithDevice(emulator);
			}

			WithProbeValues(android.WithReference(api).WaitFor(api));
			break;
		default:
			throw new DistributedApplicationException($"{Settings.Heads} names the head '{head}', which this AppHost does not have.");
	}
}

// Each resource's console log and state changes, as files the test script reads and publishes.
if (builder.Configuration[Settings.LogFolder] is { Length: > 0 } logFolder)
{
	ResourceLogFiles.WriteTo(builder, logFolder);
}

builder.Build().Run();

int? Port(string setting) => builder.Configuration[setting] is { Length: > 0 } port ? int.Parse(port, System.Globalization.CultureInfo.InvariantCulture) : null;

// Test-only values, the same on every head, so what each head receives can be compared.
void WithProbeValues<T>(IResourceBuilder<T> head) where T : IResourceWithEnvironment
{
	head
		// A loopback address that is no referenced service: a head that cannot reach the host must not get it.
		.WithEnvironment("E2E_LOOPBACK", "http://localhost:9999/unrelated")
		// An address off the host: passes as it is.
		.WithEnvironment("E2E_EXTERNAL", "https://example.com/api?x=1")
		// An alias of the service with a path: on a relayed head, the placeholder with the same path.
		.WithEnvironment("E2E_ALIAS", ReferenceExpression.Create($"{api.GetEndpoint("https")}/e2e/echo/alias?x=1"));

	// The id of a probe check to fail on purpose: proves that a failed check fails the test run.
	if (builder.Configuration[Settings.FailCheck] is { Length: > 0 } check)
	{
		head.WithEnvironment(Settings.FailCheck, check);
	}

	// The probe's slow checks, for a nightly run: a call the dev server gives up on after 100 s.
	if (builder.Configuration[Settings.SlowChecks] is { Length: > 0 } slow)
	{
		head.WithEnvironment(Settings.SlowChecks, slow);
	}
}
