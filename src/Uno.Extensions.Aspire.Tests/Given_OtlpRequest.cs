using System.Net;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Aspire.DevServer;

namespace Uno.Extensions.Aspire.Tests;

[TestClass]
public class Given_OtlpRequest
{
	[TestMethod]
	public async Task When_TheDashboardTakesGrpc_Then_TheExportIsFramedForItsService()
	{
		var destination = new TelemetryDestination("https://localhost:21088", "grpc", "x-otlp-api-key=secret");

		using var request = OtlpRequest.Create(destination, "logs", [1, 2, 3]);

		request!.RequestUri.Should().Be(new Uri("https://localhost:21088/opentelemetry.proto.collector.logs.v1.LogsService/Export"));
		request.Version.Should().Be(HttpVersion.Version20);
		request.Content!.Headers.ContentType!.MediaType.Should().Be("application/grpc");
		(await request.Content.ReadAsByteArrayAsync()).Should().Equal(0, 0, 0, 0, 3, 1, 2, 3);
		request.Headers.GetValues("x-otlp-api-key").Should().Equal("secret");
	}

	[TestMethod]
	public async Task When_TheDashboardTakesHttp_Then_TheExportIsPostedToItsSignalPath()
	{
		var destination = new TelemetryDestination("http://localhost:4318/", "http/protobuf", null);

		using var request = OtlpRequest.Create(destination, "traces", [7]);

		request!.RequestUri.Should().Be(new Uri("http://localhost:4318/v1/traces"));
		request.Content!.Headers.ContentType!.MediaType.Should().Be("application/x-protobuf");
		(await request.Content.ReadAsByteArrayAsync()).Should().Equal(7);
	}

	[TestMethod]
	public void When_TheSignalIsUnknown_Then_ThereIsNoRequest() =>
		OtlpRequest.Create(new TelemetryDestination("http://localhost:4318", "grpc", null), "profiles", [1]).Should().BeNull();

	[TestMethod]
	public void When_HeadersAreRead_Then_ValuesArePercentDecoded() =>
		OtlpRequest.ParseHeaders(" a=1 , b=x%3Dy,,c").Should().Equal(("a", "1"), ("b", "x=y"));

	[TestMethod]
	[DataRow(HttpStatusCode.OK, "0", true)]
	[DataRow(HttpStatusCode.OK, "16", false)]
	[DataRow(HttpStatusCode.OK, null, true)]
	[DataRow(HttpStatusCode.Unauthorized, null, false)]
	public void When_TheDashboardAnswers_Then_OnlyASuccessCountsAsAccepted(HttpStatusCode status, string? grpcStatus, bool accepted)
	{
		using var response = new HttpResponseMessage(status);
		if (grpcStatus is not null)
		{
			response.TrailingHeaders.Add("grpc-status", grpcStatus);
		}

		OtlpRequest.IsAccepted(response).Should().Be(accepted);
	}
}
