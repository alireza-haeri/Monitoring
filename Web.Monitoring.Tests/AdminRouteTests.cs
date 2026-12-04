using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Web.Monitoring.Admin;
using Web.Monitoring.Configuration;
using Web.Monitoring.Http;
using Web.Monitoring.Security;
using Web.Monitoring.Services;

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
/// These tests start the real endpoint routing and make real requests. They register the panel's
/// own services so the Razor Page can be reached, and they assert that routing resolves a single
/// endpoint and answers with something - which is the part that can be wrong while everything else
/// looks fine.
/// </para>
/// <para>
/// The page is a Razor Page and the data is an endpoint group, mapped from two different places,
/// and that split is exactly where a duplicate route hides: <c>/admin</c> registered both here and
/// by MapRazorPages would match twice.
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

        // The page needs the services it is constructed from. A temporary configuration database
        // that is never opened: the page reads a path and a project list, and neither requires the
        // file to exist.
        var databasePath = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "monitoring-admin-route-tests-" + Guid.NewGuid().ToString("N") + ".db");

        // Defaults for every options class the page's dependencies take. None of them is read for
        // anything this test asserts, but a missing IOptions<T> would stop the page from being
        // constructed and turn a routing test into an exception test.
        builder.Services.AddOptions();
        builder.Services.Configure<MonitoringOptions>(_ => { });
        builder.Services.Configure<StorageOptions>(_ => { });
        builder.Services.Configure<CapacityOptions>(_ => { });
        builder.Services.Configure<CompactionOptions>(_ => { });
        builder.Services.Configure<RetentionOptions>(_ => { });
        builder.Services.Configure<AdminOptions>(_ => { });

        builder.Services.AddSingleton(sp => new ConfigStore(
            databasePath,
            sp.GetRequiredService<ILogger<ConfigStore>>()));

        builder.Services.AddSingleton(sp => new ProjectRegistry(
            sp.GetRequiredService<ConfigStore>(),
            sp.GetRequiredService<IOptions<MonitoringOptions>>(),
            sp.GetRequiredService<IOptions<StorageOptions>>(),
            sp.GetRequiredService<IOptions<CapacityOptions>>(),
            sp.GetRequiredService<IOptions<CompactionOptions>>(),
            sp.GetRequiredService<IOptions<RetentionOptions>>(),
            sp.GetRequiredService<ILogger<ProjectRegistry>>()));

        builder.Services.AddSingleton<AdminAuthService>();

        // The panel's endpoints take the supervisor and the probe state as parameters. A parameter
        // the container cannot resolve as a service is not an error at registration time: it is
        // read from the request body instead, and a GET does not allow a body — so the route fails
        // to build and the host never starts. The application registers all of these; a test host
        // that leaves them out reproduces a failure that looks nothing like a missing service.
        builder.Services.AddHttpClient();
        builder.Services.AddSingleton<MonitoringState>();
        builder.Services.AddSingleton<ProbeHttpClient>();
        builder.Services.AddSingleton<ProjectSupervisor>();

        // A Razor Page is found through application parts, and the parts an application is given
        // for free are discovered from IWebHostEnvironment.ApplicationName — the entry assembly's
        // name. Under `dotnet test` that name belongs to the test host, so the page is in
        // Web.Monitoring.dll and invisible to the router: /admin answers 404 with an empty body
        // while every endpoint route in the same assembly works. Naming the assembly here is
        // exactly what the application gets from its own name, and it is the one thing this host
        // cannot inherit.
        builder.Services
            .AddRazorPages()
            .AddApplicationPart(typeof(AdminEndpoints).Assembly);

        // Razor Pages brings the authorization services with it. Registered here as well so that
        // the pipeline's dependency is stated in this file rather than inherited from a call two
        // lines above — the reason is not that the host otherwise fails to start, which is what
        // an earlier reading of a failure claimed.
        builder.Services.AddAuthorization();

        try
        {
            _app = builder.Build();

            // Everything below is checked from outside the host, so a failure that has no answer
            // has nothing to report: an ambiguous route or a page that cannot render leaves the
            // connection closed and the body empty, which is indistinguishable from a page that
            // drew nothing. The exception report is what turns those into a sentence.
            _app.UseDeveloperExceptionPage();

            // The page and its data are mapped separately, which is the arrangement these tests
            // exist to check: one of them answering /admin twice is the failure that took the
            // panel down.
            _app.MapAdminPanel();
            _app.MapRazorPages();

            await _app.StartAsync();
        }
        catch (Exception exception)
        {
            // A host that will not start is the failure these tests cannot answer anything about,
            // and the reason for it is reported as a wall of frames in which the one line that
            // names the missing service is the line that gets cut. Saying it here turns that into
            // a sentence a person can act on.
            throw new InvalidOperationException(DescribeStartupFailure(exception), exception);
        }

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
    /// Every reason the host gave for refusing to start, innermost last, on one line each.
    /// <para>
    /// A dependency-injection failure arrives wrapped: the host reports that it could not start,
    /// the container reports which service it could not build, and the line that names the
    /// missing service is the one that gets cut when the runner trims the report. Flattening the
    /// chain here keeps the useful half.
    /// </para>
    /// </summary>
    private static string DescribeStartupFailure(Exception exception)
    {
        var reasons = new List<string>();

        // Innermost first: the outer wrappers say that the host did not start, and the one at
        // the bottom says which service was missing. A report that is trimmed keeps its head, so
        // the half worth reading has to be at the head.
        for (var current = exception; current is not null; current = current.InnerException)
        {
            reasons.Insert(0, current.GetType().Name + ": " + current.Message);

            // A cycle in the inner-exception chain would otherwise spin here forever.
            if (reasons.Count >= 6)
            {
                break;
            }
        }

        return "The panel's host did not start. " + string.Join(" | ", reasons);
    }

    /// <summary>
    /// Whatever the server said about this request, as one string for the assertions below.
    /// <para>
    /// An ambiguous route is refused by the routing middleware before a handler is reached, so it
    /// is told apart from a broken handler by the text of the answer rather than by its status.
    /// </para>
    /// </summary>
    private async Task<(int Status, string Body)> DescribeAsync(string path)
    {
        try
        {
            var response = await _client.GetAsync(path);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        catch (HttpRequestException exception)
        {
            // The server closed the connection instead of answering. That is a failure too, and
            // naming it keeps the assertion message about the request rather than about the
            // exception the test client threw.
            return (0, exception.Message);
        }
    }

    /// <summary>
    /// The first part of an answer, long enough to recognise and short enough to read. A page that
    /// fails to render can answer with the whole of an exception report, and a test message that
    /// buries its own sentence under it is worse than one with no body at all.
    /// </summary>
    private static string Shorten(string body)
    {
        var trimmed = body.Trim();
        return trimmed.Length <= 400 ? trimmed : trimmed[..400] + "…";
    }

    [Theory]
    [InlineData("/admin")]
    [InlineData("/admin/")]
    public async Task ThePanelAnswersOneEndpointWhicheverWayTheSlashIsWritten(string path)
    {
        var (status, body) = await DescribeAsync(path);

        Assert.DoesNotContain("matched multiple endpoints", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AmbiguousMatchException", body, StringComparison.OrdinalIgnoreCase);

        // Neither of those holds for a 404 either, and a 404 is the panel being unreachable — the
        // failure this file exists to catch, arriving wearing the clothes of a pass. The page must
        // answer, not merely fail to complain.
        Assert.True(
            status is >= 200 and < 300,
            $"{path} answered {status} instead of the page. {Shorten(body)}");
    }

    [Theory]
    [InlineData("/admin/api/state")]
    [InlineData("/admin/api/state/")]
    public async Task ThePanelApiAlsoResolvesOneEndpoint(string path)
    {
        var (status, body) = await DescribeAsync(path);

        Assert.DoesNotContain("matched multiple endpoints", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AmbiguousMatchException", body, StringComparison.OrdinalIgnoreCase);

        // Not a success: the endpoint asks for a session and this client has none, so 401 is the
        // expected answer. What must not happen is 404 or 405, which say the route was never
        // mapped or does not accept a GET — routing failed, and the sign-in check was never
        // reached.
        Assert.False(
            status is 404 or 405,
            $"{path} answered {status}, so no endpoint resolved to it. {Shorten(body)}");
    }

    [Fact]
    public async Task ThePanelServesSomethingRatherOnlyThanRefusingEveryPath()
    {
        // The other half of the invariant: a route that resolves to nothing at all is as broken as
        // one that resolves twice. A 404 here would mean the group was never mapped.
        var response = await _client.GetAsync("/admin");
        var body = await response.Content.ReadAsStringAsync();

        Assert.DoesNotContain("matched multiple endpoints", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AmbiguousMatchException", body, StringComparison.OrdinalIgnoreCase);

        // An empty answer has three different causes and they want three different fixes: 404 is a
        // page nobody discovered, 500 is a page that was found and could not run, and 200 with
        // nothing in it is a page that ran and drew nothing. The status code says which, so it is
        // part of the message rather than something to go and find out later.
        Assert.False(
            string.IsNullOrWhiteSpace(body),
            $"GET /admin answered {(int)response.StatusCode} {response.StatusCode} with an empty body");
    }
}