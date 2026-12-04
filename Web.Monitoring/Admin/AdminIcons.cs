namespace Web.Monitoring.Admin;

/// <summary>
/// The sixteen-pixel line icons the console draws, as path data.
/// <para>
/// Inlined rather than fetched from an icon font or a CDN: the panel is served from a folder on
/// shared hosting that may have no outbound network at all, and an icon that fails to load is an
/// empty box next to a word. Stroke colour comes from the surrounding text, so a selected
/// navigation item tints its own icon without being told to.
/// </para>
/// </summary>
public static class AdminIcons
{
    private static readonly IReadOnlyDictionary<string, string> Paths = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["box"] = "M3 7.5 12 3l9 4.5v9L12 21l-9-4.5v-9Z M3 7.5 12 12l9-4.5 M12 12v9",
        ["target"] = "M12 3v3 M12 18v3 M3 12h3 M18 12h3 M12 7a5 5 0 1 0 0 10 5 5 0 0 0 0-10Z",
        ["layers"] = "M12 3 3 7.5 12 12l9-4.5L12 3Z M3 12l9 4.5 9-4.5 M3 16.5 12 21l9-4.5",
        ["database"] = "M12 3c4.4 0 8 1.1 8 2.5S16.4 8 12 8 4 6.9 4 5.5 7.6 3 12 3Z M4 5.5v13C4 19.9 7.6 21 12 21s8-1.1 8-2.5v-13 M4 12c0 1.4 3.6 2.5 8 2.5s8-1.1 8-2.5",
        ["gauge"] = "M12 20a8 8 0 1 1 8-8 M12 12l4.5-3.5",
        ["broom"] = "M13 3 8 8 M6 13l5-5 5 5-5 5-5-5Z M4 20h6",
        ["server"] = "M4 5h16v5H4z M4 14h16v5H4z M7.5 7.5h.01 M7.5 16.5h.01",
        ["list"] = "M8 6h13 M8 12h13 M8 18h13 M3.5 6h.01 M3.5 12h.01 M3.5 18h.01",
        ["plus"] = "M12 5v14 M5 12h14",
        ["out"] = "M15 4h3a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2h-3 M10 16l-4-4 4-4 M6 12h10",
        ["alert"] = "M12 4 2.5 20h19L12 4Z M12 10v4 M12 17h.01",
        ["check"] = "M4 12.5 9 17.5 20 6.5",
        ["trash"] = "M4 7h16 M9 7V5h6v2 M6 7l1 13h10l1-13"
    };

    /// <summary>
    /// The path data for an icon name. An unknown name draws nothing rather than throwing: a
    /// missing glyph is a cosmetic problem, and the panel must not turn one into an empty page.
    /// </summary>
    public static string Path(string name) =>
        Paths.TryGetValue(name ?? string.Empty, out var path) ? path : string.Empty;
}