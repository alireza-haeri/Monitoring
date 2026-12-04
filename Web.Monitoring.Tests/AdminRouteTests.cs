using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Web.Monitoring.Admin;

namespace Web.Monitoring.Tests;

/// <summary>
/// The admin panel's routes are checked by asking for them, because the failure that matters here
/// is not a wrong answer but no answer at all.
/// <para>
/// Registering <c>GET /admin</c> and <c>GET /admin/</c> looks harmless and is not: a trailing
/// slash is not significant to the router, so both templates normalise to the same pattern, every
/// request matches twice, and ASP.NET Core throws AmbiguousMatchException before any handler runs.
/// The panel is then completely unreachable and the only symptom is a 500 page - which is what
/// happened on a real machine, after the panel had passed every test that existed.
/// </para>
/// <para>
/// These tests start the real endpoint routing and make real requests. They do not assert that the
/// handlers succeed - this host registers none of the panel's services - only that routing resolves
/// a single endpoint, which is the part that can be wrong while everything else looks fine.
/// </para>
/// </summary>
public class AdminRouteTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),
            EnvironmentName = "Development",
        });

        // Port 0 lets the operating system choose, so the tests never collide with each other or
        // with anything already running on the machine - including a developer's own instance.
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        _app = builder.Build();
        _app.MapAdminPanel();

        await _app.StartAsync();

        _client = new HttpClient
        {
            BaseAddress = new Uri(_app.Urls.First()),
            Timeout = TimeSpan.FromSeconds(20),
        };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();

        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await _app.StopAsync(grace.Token);
        }
        catch (OperationCanceledException)
        {
            // The host did not stop inside the grace period. The test process is ending anyway,
            // and a host that will not stop is not a reason to fail a routing test.
        }

        if (_app is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync();
        }
    }

    /// <summary>
    /// Whatever the server said about this request. An ambiguous route is reported by the routing
    /// middleware before a handler is reached, so the two failures are told apart by the text.
    /// </summary>
    private async Task<string> DescribeAsync(string path)
    {
        try
        {
            var response = await _client.GetAsync(path);
            return await response.Content.ReadAsStringAsync();
        }
        catch (HttpRequestException exception)
        {
            return exception.Message;
        }
    }

    [Theory]
    [InlineData("/admin")]
    [InlineData("/admin/")]
    public async Task ThePanelAnswersOneEndpointWhicheverWayTheSlashIsWritten(string path)
    {
        var body = await DescribeAsync(path);

        Assert.DoesNotContain("matched multiple endpoints", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AmbiguousMatchException", body, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("/admin/api/state")]
    [InlineData("/admin/api/state/")]
    public async Task ThePanelApiAlsoResolvesOneEndpoint(string path)
    {
        var body = await DescribeAsync(path);

        Assert.DoesNotContain("matched multiple endpoints", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AmbiguousMatchException", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ThePanelServesSomethingRatherOnlyThanRefusingEveryPath()
    {
        // The other half of the invariant: a route that resolves to nothing at all is as broken as
        // one that resolves twice. A 404 here would mean the group was never mapped.
        var body = await DescribeAsync("/admin");

        Assert.DoesNotContain("matched multiple endpoints", body, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(body), "the panel answered with an empty body");
    }
}