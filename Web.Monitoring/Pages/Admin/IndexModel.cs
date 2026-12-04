using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;
using Web.Monitoring.Admin;
using Web.Monitoring.Configuration;

namespace Web.Monitoring.Pages.Admin;

/// <summary>
/// The admin console's page.
/// <para>
/// It decides one thing and nothing else: whether the caller is signed in, and what the page needs
/// to know to draw itself. Every number on the console - how full a database is, what a probe
/// answered, what a retention rule says - comes from <c>/admin/api/state</c> after the page has
/// loaded, because that is the only copy of it that is current. The page's job is the shell: the
/// navigation, the project list, and the words that say what each section is for.
/// </para>
/// </summary>
public sealed class IndexModel : PageModel
{
    private readonly AdminAuthService _auth;
    private readonly IOptions<AdminOptions> _options;
    private readonly ConfigStore _store;
    private readonly ProjectRegistry _registry;

    public IndexModel(
        AdminAuthService auth,
        IOptions<AdminOptions> options,
        ConfigStore store,
        ProjectRegistry registry)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    /// <summary>Whether the panel is switched on at all. Off means the sign-in card says so.</summary>
    public bool Enabled { get; private set; }

    /// <summary>Whether this request carries a session that has not expired.</summary>
    public bool SignedIn { get; private set; }

    public string Username { get; private set; } = string.Empty;

    /// <summary>
    /// Proves a state-changing request came from this page rather than from a form on someone
    /// else's. Empty while signed out, and never a secret in its own right: it is derived from the
    /// session cookie, which the browser will not send to another site.
    /// </summary>
    public string CsrfToken { get; private set; } = string.Empty;

    public string ConfigDatabasePath { get; private set; } = string.Empty;

    /// <summary>
    /// False when the configuration database could not be opened. The page then says so, because a
    /// console that silently discards every edit is worse than one that admits it cannot save.
    /// </summary>
    public bool UsingConfigDatabase { get; private set; }

    public IReadOnlyList<ProjectOption> Projects { get; private set; } = Array.Empty<ProjectOption>();

    /// <summary>
    /// The sections of the console, in the order they are drawn. The navigation is built from this
    /// list and so is every heading, which is why the words live here rather than in the view or in
    /// the script: one list, one place to change them.
    /// </summary>
    public static IReadOnlyList<Section> Sections { get; } = new Section[]
    {
        new("project", "Overview", "box", "Project", "Project",
            "Which application this is, where its own database lives, and whether it is being watched at all."),
        new("probes", "Probes", "target", "Probes", "Project",
            "What is scraped for metrics and what is asked for health, how often, and under which label each row is stored."),
        new("retention", "Retention", "layers", "Retention", "Storage",
            "How long raw rows are kept before they are summarised, and how long each summary layer is kept."),
        new("capacity", "Capacity", "gauge", "Capacity", "Storage",
            "How full the database is right now, and the ladder that decides what happens as it fills."),
        new("storage", "Writing", "database", "Writing", "Storage",
            "How rows are batched into the database: how big a transaction may be, how long a command may take, and how long the run log is kept."),
        new("compaction", "Compaction", "broom", "Compaction", "Storage",
            "When raw rows are folded into the summaries that the dashboard reads."),
        new("host", "Host", "server", "Host", "System",
            "Timeouts, the watchdog, sign-in limits, and the password of this panel."),
        new("activity", "Activity", "list", "Activity", "System",
            "Every change made through this panel, who made it, and when.")
    };

    /// <summary>The section the console opens on.</summary>
    public string InitialSection => Sections[0].Key;

    public void OnGet()
    {
        Enabled = _options.Value.Enabled;
        UsingConfigDatabase = _registry.UsingConfigDatabase;
        ConfigDatabasePath = _store.Path;

        // Two statements, not one. An out parameter inside a short-circuit is one the compiler has
        // to treat as possibly never written, so the session has to be checked before its username
        // is read.
        var token = Request.Cookies[AdminAuthService.CookieName];
        var sessionValid = _auth.TryValidateSession(token, out var username, out _);

        SignedIn = Enabled && _options.Value.Enabled && sessionValid && token is not null;
        Username = SignedIn ? username : string.Empty;
        CsrfToken = SignedIn && token is not null ? _auth.CsrfTokenFor(username, token) : string.Empty;

        Projects = _registry.Projects
            .Select(project => new ProjectOption(
                project.Name,
                ProjectConfig.NameFromConnectionString(project.ConnectionString)))
            .ToArray();
    }

    /// <summary>One entry of the navigation.</summary>
    /// <param name="Key">What the script is told to draw.</param>
    /// <param name="Label">The word on the button.</param>
    /// <param name="Icon">A key into the icon set the layout draws.</param>
    /// <param name="Title">The heading at the top of the section.</param>
    /// <param name="Group">The heading above the button in the navigation.</param>
    /// <param name="Subtitle">One sentence saying what the section is for.</param>
    public sealed record Section(
        string Key,
        string Label,
        string Icon,
        string Title,
        string Group,
        string Subtitle);

    /// <summary>
    /// A project as the navigation needs to know it: the name it is filed under, and the database
    /// the connection string points at. Nothing else - the settings themselves are fetched.
    /// </summary>
    /// <param name="Name">The project's name.</param>
    /// <param name="Database">The database derived from its connection string.</param>
    public sealed record ProjectOption(string Name, string Database);
}