using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using octo_fiesta.Controllers;
using octo_fiesta.Services.Validation;

namespace octo_fiesta.Tests;

public class CorsTests
{
    [Fact]
    public async Task BrowserPreflightSucceedsButActualRequestStillRequiresCredentials()
    {
        await using var factory = new WebApplicationFactory<SubsonicController>()
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                services.RemoveAll<IStartupValidator>()));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Origin", "https://player.example");
        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/rest/search3");
        preflight.Headers.Add("Access-Control-Request-Method", "POST");
        preflight.Headers.Add("Access-Control-Request-Headers", "content-type");

        using var response = await client.SendAsync(preflight);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("POST", response.Headers.GetValues("Access-Control-Allow-Methods"));

        using var actual = await client.PostAsync("/rest/search3", null);
        Assert.Equal(HttpStatusCode.Unauthorized, actual.StatusCode);
    }
}
