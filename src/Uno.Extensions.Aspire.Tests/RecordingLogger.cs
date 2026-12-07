using Microsoft.Extensions.Logging;

namespace Uno.Extensions.Aspire.Tests;

internal sealed class RecordingLogger<T> : ILogger<T>
{
	private readonly List<string> _messages = new();
	private readonly List<string> _warnings = new();

	public IReadOnlyList<string> Messages => _messages;

	/// <summary>The messages logged at <see cref="LogLevel.Warning"/> or above.</summary>
	public IReadOnlyList<string> Warnings => _warnings;

	public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

	public bool IsEnabled(LogLevel logLevel) => true;

	public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
	{
		var message = formatter(state, exception);
		lock (_messages)
		{
			_messages.Add(message);
			if (logLevel >= LogLevel.Warning)
			{
				_warnings.Add(message);
			}
		}
	}
}
