namespace Web.Monitoring.Http;

/// <summary>
/// Makes every probe ask for a url nobody has asked for before. Caches - IIS output
/// caching, a CDN in front of the API, a reverse proxy - key on the whole url, so a
/// random parameter is what guarantees the answer describes the service *now* instead
/// of replaying a stored copy from a moment when it was healthy.
/// </summary>
public static class CacheBuster
{
    public static string AddRandomQuery(string url)
    {
        var value = Random.Shared.NextInt64().ToString(CultureInfo.InvariantCulture);
        var separator = url.Contains('?') ? '&' : '?';

        return $"{url}{separator}_={value}";
    }
}
