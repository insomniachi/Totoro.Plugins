using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace Totoro.Plugins.Tests;

/// <summary>Writes warnings to the test's output, which a failed test prints: providers log why they found nothing.</summary>
internal sealed class TestOutputLogger(ITestOutputHelper output) : ILoggerProvider, ILogger
{
	public ILogger CreateLogger(string categoryName) => this;

	public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Warning and not LogLevel.None;

	public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

	public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
	{
		if (!IsEnabled(logLevel))
		{
			return;
		}

		try
		{
			output.WriteLine($"{logLevel}: {formatter(state, exception)}{(exception is null ? "" : $"\n{exception}")}");
		}
		catch (InvalidOperationException)
		{
			// The test has ended: a provider's background work can still log.
		}
	}

	public void Dispose()
	{
	}
}

internal static class TestOutputLoggerExtensions
{
	public static IServiceCollection AddTestLogging(this IServiceCollection services, ITestOutputHelper output) =>
		services.AddLogging(x => x.AddProvider(new TestOutputLogger(output)));
}
