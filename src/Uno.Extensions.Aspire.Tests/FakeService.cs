using System.Net;

namespace Uno.Extensions.Aspire.Tests;

/// <summary>
/// Stands in for a service on the AppHost's machine: records what reaches it and answers as told.
/// </summary>
internal sealed class FakeService : HttpMessageHandler
{
	private readonly List<Received> _requests = [];

	/// <summary>The answer to every request; 200 with no body by default.</summary>
	internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Answer { get; set; } =
		(_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

	internal IReadOnlyList<Received> Requests
	{
		get
		{
			lock (_requests)
			{
				return [.. _requests];
			}
		}
	}

	protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
		var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
			.ToDictionary(header => header.Key, header => string.Join(", ", header.Value), StringComparer.OrdinalIgnoreCase);
		lock (_requests)
		{
			_requests.Add(new Received(request.Method.Method, request.RequestUri!, headers, body));
		}

		return await Answer(request, cancellationToken);
	}

	internal sealed record Received(string Method, Uri Address, IReadOnlyDictionary<string, string> Headers, string? Body);
}
