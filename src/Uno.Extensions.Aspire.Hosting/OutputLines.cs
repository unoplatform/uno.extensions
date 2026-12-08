namespace Aspire.Hosting;

/// <summary>
/// The output lines of a child process, which a forwarding thread adds while the AppHost reads them.
/// </summary>
internal sealed class OutputLines
{
	private readonly List<string> _lines = [];

	public void Add(string line)
	{
		lock (_lines)
		{
			_lines.Add(line);
		}
	}

	public string[] ToArray()
	{
		lock (_lines)
		{
			return [.. _lines];
		}
	}

	/// <summary>
	/// The last line with text, trimmed, as <c>-getProperty</c> prints a property's value; empty when there is none.
	/// </summary>
	public string LastLine() => ToArray().LastOrDefault(line => line.Trim().Length > 0)?.Trim() ?? "";
}
