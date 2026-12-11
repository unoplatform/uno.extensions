namespace Aspire.Hosting;

internal static class PhysicalDeviceId
{
	// Only literal serials, never options, shell arguments or MSBuild expressions.
	internal static bool IsAndroid(string? value) => value is { Length: > 0 } && char.IsAsciiLetterOrDigit(value[0])
		&& !value.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase)
		&& value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':');

	// Legacy hardware UDIDs are 40 hex digits; newer ones have an 8-digit prefix and a 16-digit suffix.
	internal static bool IsIOS(string? value) => value is { Length: 40 } && value.All(char.IsAsciiHexDigit)
		|| value is { Length: 25 } && value[8] == '-' && value[..8].All(char.IsAsciiHexDigit) && value[9..].All(char.IsAsciiHexDigit);
}
