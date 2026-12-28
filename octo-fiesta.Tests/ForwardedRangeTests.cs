using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using octo_fiesta.Controllers;
using octo_fiesta.Services.Validation;

namespace octo_fiesta.Tests;

public class ForwardedRangeTests
{
    [Theory]
    [InlineData(2, HttpStatusCode.PartialContent, "bytes 2-3/4")]
    [InlineData(5, HttpStatusCode.RequestedRangeNotSatisfiable, "bytes */4")]
    public async Task SharePreservesRangeStatusAndHeader(int start, HttpStatusCode status, string range)
    {
        await using var factory = new WebApplicationFactory<SubsonicController>()
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<IStartupValidator>();
                services.AddHttpClient(string.Empty).ConfigurePrimaryHttpMessageHandler(() => new ShareHandler());
            }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Range = new RangeHeaderValue(start, null);
        client.DefaultRequestHeaders.Add("Origin", "https://player.example");
        using var response = await client.GetAsync("/share/s/example");

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(range, response.Content.Headers.ContentRange?.ToString());
        if (status == HttpStatusCode.PartialContent)
        {
            Assert.Equal(new byte[] { 2, 3 }, await response.Content.ReadAsByteArrayAsync());
            Assert.Contains("Content-Range", response.Headers.GetValues("Access-Control-Expose-Headers").Single());
        }
    }

    private sealed class ShareHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var start = request.Headers.Range!.Ranges.Single().From;
            var valid = start == 2;
            var response = new HttpResponseMessage(valid ? HttpStatusCode.PartialContent : HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                Content = new ByteArrayContent(valid ? [2, 3] : [])
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/flac");
            response.Content.Headers.ContentRange = valid ? new ContentRangeHeaderValue(2, 3, 4) : new ContentRangeHeaderValue(4);
            return Task.FromResult(response);
        }
    }
}
