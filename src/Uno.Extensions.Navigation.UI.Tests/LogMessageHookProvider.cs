using System;
using Microsoft.Extensions.Logging;

namespace Uno.Extensions.Navigation.UI.Tests;

/// <summary>
/// Runs an action, once, synchronously inside the first log call whose message starts with a
/// given prefix, so a test can act at the exact point in navigation that writes that line.
/// </summary>
internal sealed class LogMessageHookProvider : ILoggerProvider
{
	private readonly string _messagePrefix;
	private Action? _onMessage;

	public LogMessageHookProvider(string messagePrefix, Action onMessage)
	{
		_messagePrefix = messagePrefix;
		_onMessage = onMessage;
	}

	/// <summary>
	/// Gets a value indicating whether the action has run.
	/// </summary>
	public bool HasFired => _onMessage is null;

	public ILogger CreateLogger(string categoryName) => new HookLogger(this);

	public void Dispose()
	{
	}

	private void OnLog(string message)
	{
		if (_onMessage is { } action && message.StartsWith(_messagePrefix, StringComparison.Ordinal))
		{
			_onMessage = null;
			action();
		}
	}

	private sealed class HookLogger : ILogger
	{
		private readonly LogMessageHookProvider _owner;

		public HookLogger(LogMessageHookProvider owner)
		{
			_owner = owner;
		}

		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => default;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
			=> _owner.OnLog(formatter(state, exception));
	}
}
