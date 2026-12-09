using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using NodePilot.Api.Tests.TestSupport;
using Xunit;

namespace NodePilot.Api.Tests.Hosting;

[Collection(ApiPipelineCollection.Name)]
public sealed class AnonymousOperationalEndpointLimitsTests
{
    [Theory]
    [InlineData("/api/auth/oidc/callback", 50)]
    [InlineData("/healthz/ready", 120)]
    [InlineData("/healthz/directory", 120)]
    public async Task AnonymousBurst_IsRejectedAtTheConfiguredEndpointLimit(string path, int limit)
    {
        using var factory = new ApiPipelineFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        for (var i = 0; i < limit; i++)
        {
            using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
            response.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        }

        using var blocked = await client.GetAsync(path, TestContext.Current.CancellationToken);
        blocked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }
}
