namespace AspireE2E.AppHost;

// The settings build/test-scripts/aspire-e2e.py passes in the AppHost's environment.
internal static class Settings
{
	internal const string ApiHttpPort = "E2E_API_HTTP_PORT";
	internal const string ApiHttpsPort = "E2E_API_HTTPS_PORT";
	internal const string Heads = "E2E_HEADS";
	internal const string LogFolder = "E2E_LOG_DIR";
	internal const string FailCheck = "E2E_FAIL_CHECK";

	internal const string DesktopHead = "desktop";
}
