namespace AspireE2E.AppHost;

// The settings build/test-scripts/aspire-e2e.py passes in the AppHost's environment.
internal static class Settings
{
	internal const string ApiHttpPort = "E2E_API_HTTP_PORT";
	internal const string ApiHttpsPort = "E2E_API_HTTPS_PORT";
	internal const string Heads = "E2E_HEADS";
	internal const string LogFolder = "E2E_LOG_DIR";
	internal const string FailCheck = "E2E_FAIL_CHECK";
	internal const string SlowChecks = "E2E_SLOW_CHECKS";

	internal const string DesktopHead = "desktop";
	internal const string AndroidHead = "android";

	// The serial of the running emulator the Android head deploys to, such as emulator-5554. Pinned, so the head never asks
	// which target to use, and never deploys to a phone attached to the same machine.
	internal const string AndroidEmulator = "E2E_ANDROID_EMULATOR";
}
