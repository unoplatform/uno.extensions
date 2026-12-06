using Microsoft.Extensions.Logging;

namespace Uno.Extensions.Aspire.Hosting.Tests;

internal sealed class ListLogger : ILogger
{
	public List<(LogLevel Level, string Message)> Entries { get; } = [];

	public IDisposable? BeginScope<TState>(TState state)
		where TState : notnull => null;

	public bool IsEnabled(LogLevel logLevel) => true;

	// The dev server's output is forwarded from other threads.
	public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
	{
		lock (Entries)
		{
			Entries.Add((logLevel, formatter(state, exception)));
		}
	}

	/// <summary>
	/// The messages logged so far, one per line, for a failure message.
	/// </summary>
	public string Dump()
	{
		lock (Entries)
		{
			return string.Join(Environment.NewLine, Entries.Select(entry => entry.Message));
		}
	}
}
