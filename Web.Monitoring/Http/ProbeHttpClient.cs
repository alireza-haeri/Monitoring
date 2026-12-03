namespace Web.Monitoring.Http;

/// <summary>
/// The HTTP call every probe makes: random query string, configured timeout, and no
/// interpretation of the answer - a probe decides for itself what a 503 from
/// <c>/health</c> means and what a 500 from <c>/metrics</c> means.
/// </summary>
public sealed class ProbeHttpClient
{
    /// <summary>
    /// Named client registered with an infinite timeout, because the timeout belongs to
    /// configuration (<c>Monitoring:HttpTimeoutSeconds</c>) and applying it twice would
    /// make the shorter one win invisibly.
    /// </summary>
    public const string ClientName = "probe";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly MonitoringOptions _options;
    private readonly ILogger<ProbeHttpClient> _logger;

    public ProbeHttpClient(
        IHttpClientFactory httpClientFactory,
        IOptions<MonitoringOptions> options,
        ILogger<ProbeHttpClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// The header Web.Api reads when <c>/metrics</c> is protected. The name is repeated here
    /// because this project references nothing from the repository on purpose; it must stay
    /// identical to <c>MetricsOptions.TokenHeaderName</c> in Shared.Web.
    /// </summary>
    public const string TokenHeaderName = "X-Metrics-Token";

    /// <summary>
    /// Returns whatever the target answered, including 4xx and 5xx. Only a transport
    /// failure - no route, refused connection, TLS error - or the timeout throws.
    /// <para>
    /// The probe's own options travel with the call so its token, when configured, is sent:
    /// a scrape of a protected <c>/metrics</c> is answered with 401 without it, and the
    /// probe would report a failed run forever.
    /// </para>
    /// </summary>
    public async Task<ProbeResponse> GetAsync(ProbeOptions probe, CancellationToken cancellationToken)
    {
        var url = probe.Url!;
        var requestUrl = CacheBuster.AddRandomQuery(url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.HttpTimeout);

        var client = _httpClientFactory.CreateClient(ClientName);
        var startedAt = Stopwatch.GetTimestamp();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUrl);
            if (!string.IsNullOrWhiteSpace(probe.Token))
            {
                request.Headers.TryAddWithoutValidation(TokenHeaderName, probe.Token.Trim());
            }

            using var response = await client.SendAsync(
                request, HttpCompletionOption.ResponseContentRead, timeout.Token);
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            var duration = Stopwatch.GetElapsedTime(startedAt);

            _logger.LogDebug(
                "Probe {Url} answered HTTP {StatusCode} in {DurationMs:0}ms.",
                requestUrl, (int)response.StatusCode, duration.TotalMilliseconds);

            return new ProbeResponse((int)response.StatusCode, body, duration);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{url} did not answer within {_options.HttpTimeout.TotalSeconds:0.#}s.");
        }
    }
}
