namespace Web.Monitoring.Admin;

/// <summary>
/// The admin panel's page: one HTML document, no framework, no build step.
/// <para>
/// Embedded rather than served from wwwroot on purpose. This project publishes to a folder on
/// shared hosting, and a static asset that has to be copied alongside the binaries is a static
/// asset that goes missing after a deployment - leaving an operator with a monitor they cannot
/// reach the settings of at exactly the moment they need them. One file, compiled in, is the
/// version that cannot be lost.
/// </para>
/// <para>
/// It also means the page carries no secrets of its own: everything is fetched after the session
/// cookie has been checked, and the CSRF token is injected only into a response that has already
/// proved the caller is signed in.
/// </para>
/// </summary>
public static class AdminPage
{
    public static string Render(
        bool enabled,
        bool signedIn,
        string username,
        string csrfToken,
        string configDatabasePath,
        bool usingConfigDatabase) =>

        Template
            .Replace("__ENABLED__", enabled ? "true" : "false")
            .Replace("__SIGNED_IN__", signedIn ? "true" : "false")
            .Replace("__USERNAME__", Escape(username))
            .Replace("__CSRF__", Escape(csrfToken))
            .Replace("__DBPATH__", Escape(configDatabasePath))
            .Replace("__USINGDB__", usingConfigDatabase ? "true" : "false");

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("<", "&lt;").Replace(">", "&gt;");

    private const string Template = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Monitoring</title>
<style>
  :root { color-scheme: light dark; --line: #444; --muted: #888; --bad: #d33; --good: #2a7; }
  * { box-sizing: border-box; }
  body { font: 14px/1.5 system-ui, sans-serif; margin: 0; padding: 0 1rem 3rem; max-width: 1100px; }
  h1 { font-size: 1.3rem; margin: 1rem 0 .25rem; }
  h2 { font-size: 1rem; margin: 1.5rem 0 .5rem; }
  .muted { color: var(--muted); font-size: .85rem; }
  .bar { display: flex; gap: .75rem; align-items: center; flex-wrap: wrap; border-bottom: 1px solid var(--line); padding-bottom: .5rem; }
  nav { display: flex; gap: .25rem; flex-wrap: wrap; margin: .75rem 0; }
  nav button { background: none; border: 1px solid var(--line); border-radius: 4px; padding: .3rem .6rem; cursor: pointer; font: inherit; }
  nav button[aria-selected="true"] { background: var(--line); color: inherit; }
  fieldset { border: 1px solid var(--line); border-radius: 6px; margin: 0 0 1rem; padding: .75rem; }
  legend { padding: 0 .35rem; font-weight: 600; }
  label { display: block; margin: .4rem 0 .1rem; }
  input, select, textarea { font: inherit; padding: .3rem; width: 100%; max-width: 460px; }
  input[type=checkbox] { width: auto; }
  button.primary { background: var(--line); color: inherit; border: 1px solid var(--line); border-radius: 4px; padding: .4rem .9rem; cursor: pointer; font: inherit; margin-top: .6rem; }
  button.danger { border: 1px solid var(--bad); color: var(--bad); background: none; border-radius: 4px; padding: .3rem .7rem; cursor: pointer; font: inherit; }
  table { border-collapse: collapse; width: 100%; margin-top: .5rem; }
  th, td { text-align: left; padding: .3rem .5rem; border-bottom: 1px solid var(--line); font-size: .85rem; }
  .row { display: flex; gap: 1rem; flex-wrap: wrap; }
  .card { border: 1px solid var(--line); border-radius: 6px; padding: .6rem .8rem; min-width: 180px; flex: 1; }
  .card b { display: block; font-size: 1.4rem; }
  .bad { color: var(--bad); } .good { color: var(--good); }
  #message { margin: .5rem 0; min-height: 1.2em; }
  .login { max-width: 340px; margin: 4rem auto; }
</style>
</head>
<body>
<div id="app"></div>
<script>
const CSRF = "__CSRF__";
const SIGNED_IN = __SIGNED_IN__;
const ADMIN_ENABLED = __ENABLED__;
const USERNAME = "__USERNAME__";
const DB_PATH = "__DBPATH__";
const USING_DB = __USINGDB__;
const MASK = "********";

let state = null;
let selected = null;
let section = "project";
let creating = false;

const app = document.getElementById("app");
const el = (tag, attrs, ...children) => {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(attrs || {})) {
    if (key === "class") node.className = value;
    else if (key === "html") node.innerHTML = value;
    // A function is a handler, not an attribute. setAttribute would stringify it and the browser
    // would compile that text as the body of the handler - so "onclick: signIn" became a
    // declaration that was never called, and "() => save()" became an expression that was
    // evaluated and thrown away. Every button on the page would have looked right and done
    // nothing at all.
    else if (typeof value === "function") node[key] = value;
    else node.setAttribute(key, value);
  }
  for (const child of children.flat()) node.append(child && child.nodeType ? child : document.createTextNode(child ?? ""));
  return node;
};

async function api(path, method = "GET", body) {
  const response = await fetch(path, {
    method,
    headers: { "Content-Type": "application/json", "X-Monitoring-Csrf": CSRF },
    body: body === undefined ? undefined : JSON.stringify(body)
  });
  let json = {};
  try { json = await response.json(); } catch { /* not json */ }
  if (!response.ok) throw new Error(json.message || ("HTTP " + response.status));
  return json;
}

function say(text, bad) {
  const node = document.getElementById("message");
  if (node) { node.textContent = text || ""; node.className = bad ? "bad" : "good"; }
}

function project() { return (state?.projects || []).find(p => p.name === selected); }

function field(label, value, attrs = {}) {
  return el("label", {}, el("span", { class: "muted" }, label),
    el("input", Object.assign({ value: value ?? "" }, attrs)));
}

function number(label, value, attrs = {}) {
  return field(label, value, Object.assign({ type: "number" }, attrs));
}

function check(label, value) {
  const box = el("input", { type: "checkbox" });
  box.checked = !!value;
  return el("label", { style: "display:flex;gap:.4rem;align-items:center" }, box, el("span", {}, label));
}

function loginPage() {
  app.append(
    el("div", { class: "login" },
      el("h1", {}, "Monitoring"),
      el("p", { class: "muted" }, ADMIN_ENABLED
        ? "Sign in to change what this monitor watches, how long it keeps the history, and how much room it uses."
        : "The admin panel is switched off in configuration."),
      el("fieldset", {},
        el("legend", {}, "Sign in"),
        field("Username", USERNAME || "", { autocomplete: "username" }),
        field("Password", "", { type: "password", autocomplete: "current-password" }),
        el("button", { class: "primary", onclick: signIn }, "Sign in"),
        el("p", { id: "message", class: "bad" }))));
  const inputs = app.querySelectorAll("input");
  inputs[0].focus();
}

async function signIn(event) {
  const inputs = app.querySelectorAll("input");
  try {
    await api("/admin/api/login", "POST", { username: inputs[0].value, password: inputs[1].value });
    location.reload();
  } catch (error) { say(error.message, true); }
  event.preventDefault();
}

async function signOut() {
  try { await api("/admin/api/logout", "POST", {}); } catch { /* already gone */ }
  location.reload();
}

async function load() {
  state = await api("/admin/api/state");
  if (!selected || !state.projects.some(p => p.name === selected)) selected = state.projects[0]?.name ?? null;
  render();
}

function render() {
  app.textContent = "";
  if (!state) { app.append(el("p", { class: "muted" }, "Loading…")); return; }

  app.append(el("div", { class: "bar" },
    el("h1", {}, "Monitoring"),
    el("span", { class: "muted" }, state.projects.length + " project(s) · " + state.runningProbes + " probe(s) running"),
    el("span", { style: "flex:1" }),
    el("span", { class: "muted" }, "signed in as " + USERNAME),
    el("button", { onclick: () => { creating = true; selected = null; section = "project"; render(); } }, "New project"),
    el("button", { onclick: signOut }, "Sign out")));

  if (!USING_DB) {
    app.append(el("p", { class: "bad" },
      "The configuration database is unavailable, so this page is read-only: nothing changed here will be remembered. "
      + DB_PATH));
  }

  const tabs = [["project", "Project"], ["probes", "Probes"], ["retention", "Retention"],
                ["storage", "Storage"], ["capacity", "Capacity"], ["compaction", "Compaction"],
                ["host", "Host"], ["activity", "Activity"]];

  app.append(el("nav", {}, tabs.map(([key, label]) =>
    el("button", { "aria-selected": key === section ? "true" : "false", onclick: () => { section = key; if (key !== "project") creating = false; render(); } }, label))));

  app.append(el("p", { id: "message" }));

  if (section === "activity") { renderActivity(); return; }
  if (section === "host") { renderHost(); return; }

  // Creating a project has to be reachable before any project exists, so it is not buried behind
  // a project selector that has nothing to select. It is also reachable afterwards, from the bar,
  // because the second project is usually added while the first one is in front of you.
  if (creating) { renderNewProject(); return; }

  if (!selected) { app.append(el("p", {}, "No project is configured yet. Use New project above to add the first one.")); return; }

  app.append(el("label", { class: "muted" }, "Project"),
    el("select", { onchange: event => { selected = event.target.value; render(); } },
      state.projects.map(p => el("option", { value: p.name, selected: p.name === selected ? "true" : null }, p.name))));

  const current = project();
  if (section === "project") renderProject(current);
  if (section === "probes") renderProbes(current);
  if (section === "retention") renderRetention(current);
  if (section === "storage") renderStorage(current);
  if (section === "capacity") renderCapacity(current);
  if (section === "compaction") renderCompaction(current);
}

function renderNewProject() {
  const name = el("input", { value: "", placeholder: "my-project" });
  const connectionString = el("input", { placeholder: "Server=localhost,1433;Database=Monitoring;User Id=...;Password=...;TrustServerCertificate=True" });
  const enabled = el("input", { type: "checkbox" }); enabled.checked = true;
  const sortOrder = el("input", { type: "number", value: 0 });

  const form = el("fieldset", {},
    el("legend", {}, "New project"),
    el("p", { class: "muted" },
      "A project is one monitored application with its own database, its own probes and its own retention rules. "
      + "The monitor never connects to an application's own database - this connection string is the monitor's own store. "),
    el("p", { class: "bad" },
      "Create the database first. The monitor creates the tables inside it, never the database itself, "
      + "so a connection string naming a database that does not exist will fail every write."),
    el("label", {}, el("span", { class: "muted" }, "Name (no spaces, no slash)"), name),
    el("label", {}, el("span", { class: "muted" }, "Connection string"), connectionString),
    el("label", { style: "display:flex;gap:.4rem;align-items:center" }, enabled, el("span", {}, "Enabled")),
    el("label", {}, el("span", { class: "muted" }, "Sort order"), sortOrder),
    el("button", { class: "primary", onclick: () => createProject(name, connectionString, enabled, sortOrder) }, "Create project"));

  app.append(form);
  name.focus();
}

async function createProject(nameInput, connection, enabledBox, sort) {
  const name = nameInput.value.trim();

  if (!name) { say("a project name is required", true); return; }
  if (/\s/.test(name) || name.includes("/")) { say("a project name may not contain spaces or a slash", true); return; }
  if (!connection.value.trim()) { say("a new project needs a connection string", true); return; }

  creating = false;
  selected = name;

  await run(() => api("/admin/api/projects", "POST", {
    name,
    enabled: enabledBox.checked,
    sortOrder: Number(sort.value) || 0,
    connectionString: connection.value.trim()
  }));
}

function renderProject(p) {
  const name = el("input", { value: p.name, readonly: "readonly" });
  const database = el("input", { value: p.database, readonly: "readonly" });
  const connectionString = el("input", { placeholder: "leave blank to keep the current one" });
  const enabled = el("input", { type: "checkbox" }); enabled.checked = !!p.enabled;
  const sortOrder = el("input", { type: "number", value: p.sortOrder ?? 0 });

  const form = el("fieldset", {},
    el("legend", {}, "Project"),
    el("label", {}, el("span", { class: "muted" }, "Name"), name),
    el("label", {}, el("span", { class: "muted" }, "Database (derived from the connection string)"), database),
    el("label", {}, el("span", { class: "muted" }, "Connection string"), connectionString),
    el("label", { style: "display:flex;gap:.4rem;align-items:center" }, enabled, el("span", {}, "Enabled")),
    el("label", {}, el("span", { class: "muted" }, "Sort order"), sortOrder),
    el("button", {
      class: "primary",
      onclick: () => save({
        name: p.name,
        enabled: enabled.checked,
        sortOrder: Number(sortOrder.value) || 0,
        connectionString: connectionString.value.trim() || null
      })
    }, "Save"));

  app.append(form, el("p", {},
    el("button", { class: "danger", onclick: () => removeProject(p.name) }, "Delete this project")));
}

function renderProbes(p) {
  app.append(el("h2", {}, "Metrics scrape"), probeForm(p, p.metricProbe, "/admin/api/projects/" + encodeURIComponent(p.name), "metric"));

  app.append(el("h2", {}, "Health targets"),
    el("p", { class: "muted" }, "One row per attempt in this project's HealthChecks table, stored under the target name."),
    el("table", {},
      el("tr", {}, el("th", {}, "Target"), el("th", {}, "Url"), el("th", {}, "Interval"), el("th", {}, "Delay"), el("th", {}, "Enabled"), el("th", {})),
      (p.healthTargets || []).map(t => el("tr", {},
        el("td", {}, t.target), el("td", {}, t.url || "—"), el("td", {}, t.intervalSeconds + "s"),
        el("td", {}, t.initialDelaySeconds + "s"), el("td", {}, t.enabled ? "yes" : "no"),
        el("td", {}, el("button", { class: "danger", onclick: () => removeTarget(p.name, t.target) }, "delete"))))));

  app.append(probeForm(p, { enabled: true, url: "", target: "", intervalSeconds: 60, initialDelaySeconds: 0 },
    "/admin/api/projects/" + encodeURIComponent(p.name) + "/targets", "target"));
}

function probeForm(p, probe, url, kind) {
  const form = el("fieldset", {}, el("legend", {}, kind === "metric" ? "Metrics scrape" : "New health target"));

  const tagged = (label, input, property) => {
    input.setAttribute("data-property", property);
    form.append(el("label", {}, el("span", { class: "muted" }, label), input));
  };

  if (kind === "target") {
    tagged("Target name", el("input", { placeholder: "api" }), "target");
  }

  tagged("Url", el("input", { value: probe.url || "", placeholder: "https://example.com/health" }), "url");

  if (kind === "metric") {
    tagged("Token", el("input", { value: probe.hasToken ? MASK : "", placeholder: probe.hasToken ? "unchanged" : "optional" }), "token");
  }

  tagged("Interval (seconds)", el("input", { type: "number", value: probe.intervalSeconds ?? 60 }), "intervalSeconds");
  tagged("Initial delay (seconds)", el("input", { type: "number", value: probe.initialDelaySeconds ?? 0 }), "initialDelaySeconds");

  const enabled = el("input", { type: "checkbox" });
  enabled.checked = probe.enabled !== false;
  tagged("Enabled", enabled, "enabled");

  form.append(el("button", { class: "primary", onclick: () => saveProbe(p.name, url, kind, form) }, "Save"));
  return form;
}

function readTagged(form) {
  const body = {};
  for (const input of form.querySelectorAll("input[data-property]")) {
    const property = input.getAttribute("data-property");
    if (input.type === "checkbox") body[property] = input.checked;
    else if (property === "url" || property === "target" || property === "token") body[property] = input.value.trim();
    else body[property] = Number(input.value);
  }
  return body;
}

async function saveProbe(projectName, url, kind, form) {
  const body = readTagged(form);
  if (kind === "metric") {
    const metric = {
      enabled: body.enabled, url: body.url, intervalSeconds: body.intervalSeconds,
      initialDelaySeconds: body.initialDelaySeconds
    };
    if (body.token && body.token !== MASK) metric.token = body.token;
    await run(() => api("/admin/api/projects", "POST", { name: projectName, metricProbe: metric }));
    return;
  }
  await run(() => api(url, "POST", body));
}

function renderRetention(p) {
  const rules = (p.retention?.rules || []);
  app.append(el("p", { class: "muted" },
    rules.length === 0
      ? "No rules are stored, so the built-in defaults are in force: they match the shapes a typical API exposes."
      : "The first rule that matches a metric owns it, so the catch-all “*” belongs last."));

  app.append(el("table", {},
    el("tr", {}, el("th", {}, "Name"), el("th", {}, "Pattern"), el("th", {}, "Raw minutes"), el("th", {}, "Layers"), el("th", {})),
    rules.map((rule, index) => el("tr", {},
      el("td", {}, rule.name), el("td", {}, rule.pattern), el("td", {}, String(rule.rawRetentionMinutes)),
      el("td", {}, (rule.levels || []).map(l => l.bucketMinutes + "m/" + l.retentionDays + "d").join(", ") || "—"),
      el("td", {}, el("button", { class: "danger", onclick: () => dropRule(p, index) }, "delete"))))));

  const form = el("fieldset", {},
    el("legend", {}, "Add a rule"),
    field("Name", ""), field("Pattern", "*", { placeholder: "*_business_*" }),
    number("Raw retention (minutes)", 1440),
    el("p", { class: "muted" }, "Layers, as “bucketMinutes:days,…” — each must be a whole multiple of the one before it."),
    field("Layers", "", { placeholder: "5:14, 60:90, 1440:365" }),
    check("Enabled", p.retention?.enabled !== false),
    number("Minimum raw minutes", p.retention?.minimumRawMinutes ?? 30),
    check("Tighten under pressure", p.retention?.tightenUnderPressure !== false),
    el("button", { class: "primary", onclick: () => addRule(p, form) }, "Save"));
  app.append(form);
}

function renderStorage(p) { renderOptions(p, "storage", [
  ["SpanMinutes", "Span (minutes)"], ["MaxSpanMinutes", "Maximum span (minutes)"],
  ["MaxRowsPerTransaction", "Maximum rows per transaction"], ["MaxSpansPerPass", "Maximum spans per pass"],
  ["SpanPauseMilliseconds", "Pause between spans (ms)"], ["EmergencyBatchRows", "Emergency batch rows"],
  ["CommandTimeoutSeconds", "Command timeout (seconds)"], ["RunLogRetentionDays", "Run log retention (days)"]
], [["deduplicatePayloads", "Deduplicate health payloads"]]); }

function renderCapacity(p) {
  const s = p.storageState;
  const capacity = p.capacity || {};
  app.append(el("div", { class: "row" },
    card("Fill", s?.capacity ? (s.capacity.usedPercentOfMax ?? 0).toFixed(1) + "%" : "—", s?.capacity?.level || "not measured"),
    card("Database", (s?.capacity?.usedMb ?? 0).toFixed(0) + " MB", "of " + ((s?.capacity?.maxMb ?? 0).toFixed(0)) + " MB"),
    card("Refused writes", String(s?.writeFaults ?? 0), s?.metricWritesPaused ? "metric writes paused" : "writing"),
    card("Last pass", s?.lastCompaction ? s.lastCompaction.status : "—", s?.lastCompaction?.trigger || "")));

  app.append(el("p", {}, el("button", { class: "primary", onclick: () => compact(p.name) }, "Compact now")));

  const ladder = el("fieldset", {}, el("legend", {}, "Ladder"));
  const ladderFields = [
    ["budgetTargetPercent", "Budget target %", capacity.budgetTargetPercent ?? 75],
    ["compactEarlyPercent", "Compact early %", capacity.compactEarlyPercent ?? 75],
    ["trimPercent", "Trim %", capacity.trimPercent ?? 85],
    ["healthOnlyPercent", "Health only %", capacity.healthOnlyPercent ?? 93],
    ["emergencyPercent", "Emergency %", capacity.emergencyPercent ?? 97],
    ["pollMinutes", "Poll (minutes)", capacity.pollMinutes ?? 5],
    ["maxDatabaseSizeMb", "Maximum database size (MB, blank = whatever the file allows)", capacity.maxDatabaseSizeMb ?? ""],
    ["emergencyMaxBatchesPerCycle", "Emergency batches per cycle", capacity.emergencyMaxBatchesPerCycle ?? 200]
  ];
  for (const [property, label, value] of ladderFields) {
    const input = el("input", { type: "number", value: value ?? "" });
    input.setAttribute("data-property", property);
    ladder.append(el("label", {}, el("span", { class: "muted" }, label), input));
  }
  const enabled = el("input", { type: "checkbox" });
  enabled.checked = capacity.enabled !== false;
  enabled.setAttribute("data-property", "enabled");
  ladder.append(el("label", { style: "display:flex;gap:.4rem;align-items:center" }, enabled, el("span", {}, "Enabled")));
  ladder.append(el("button", { class: "primary", onclick: () => saveSection(p, "capacity", ladder) }, "Save"));
  app.append(ladder);
}

function card(title, value, note) {
  return el("div", { class: "card" }, el("span", { class: "muted" }, title), el("b", {}, value), el("span", { class: "muted" }, note || ""));
}

function renderCompaction(p) { renderOptions(p, "compaction", [
  ["PollMinutes", "Poll (minutes)"], ["MinIntervalMinutes", "Minimum interval (minutes)"],
  ["ShrinkMinimumDeletedRows", "Shrink after this many deleted rows"], ["PassTimeoutSeconds", "Pass timeout (seconds)"]
], [["enabled", "Enabled"], ["triggerOnCapacity", "Trigger on capacity"], ["shrinkAfterCompaction", "Shrink the file after a pass"]],
  "runAtHoursUtc"); }

function renderOptions(p, key, numbers, flags, arrayKey) {
  const source = p[key] || {};
  const form = el("fieldset", {}, el("legend", {}, key));

  const tagged = (label, input, property) => {
    input.setAttribute("data-property", property);
    form.append(el("label", {}, el("span", { class: "muted" }, label), input));
  };

  for (const [property, label] of numbers) {
    const input = el("input", { type: "number", value: source[property] ?? "" });
    tagged(label, input, property);
  }

  if (arrayKey) {
    const input = el("input", { value: (source[arrayKey] || []).join(", "), placeholder: "2, 8, 14, 20" });
    tagged("Run at these UTC hours (comma separated)", input, arrayKey);
  }

  for (const [property, label] of flags) {
    const input = el("input", { type: "checkbox" });
    input.checked = !!source[property];
    tagged(label, input, property);
  }

  form.append(el("button", { class: "primary", onclick: () => saveSection(p, key, form) }, "Save"));
  app.append(form);
}

function renderHost() {
  const host = state.host || {};
  const self = host.selfHealth || {};
  app.append(el("fieldset", {},
    el("legend", {}, "Self health"),
    field("Url", self.url || ""),
    number("Interval (seconds)", self.intervalSeconds ?? 60),
    number("Initial delay (seconds)", self.initialDelaySeconds ?? 10),
    check("Enabled", self.enabled !== false)));

  app.append(el("fieldset", {},
    el("legend", {}, "Host"),
    number("HTTP timeout (seconds)", host.httpTimeoutSeconds ?? 15),
    number("Unhealthy after N failures", host.unhealthyAfterConsecutiveFailures ?? 3),
    number("Configuration poll (seconds)", host.configPollSeconds ?? 20),
    number("Watchdog poll (seconds)", host.watchdogPollSeconds ?? 60),
    number("Watchdog stale factor", host.watchdogStaleFactor ?? 4),
    number("Session hours", host.sessionHours ?? 12),
    number("Login attempts before lock", host.loginMaxAttempts ?? 5),
    number("Lock minutes", host.loginLockMinutes ?? 15),
    el("button", { class: "primary", onclick: () => saveHost() }, "Save")));

  app.append(el("fieldset", {},
    el("legend", {}, "Password"),
    field("Current password", "", { type: "password", autocomplete: "current-password" }),
    field("New password (at least 8 characters)", "", { type: "password", autocomplete: "new-password" }),
    el("button", { class: "primary", onclick: () => changePassword() }, "Change password")));
}

function renderActivity() {
  app.append(el("table", {},
    el("tr", {}, el("th", {}, "When (UTC)"), el("th", {}, "Who"), el("th", {}, "What"), el("th", {}, "Detail")),
    (state.audit || []).map(entry => el("tr", {},
      el("td", {}, (entry.atUtc || "").replace("T", " ").slice(0, 19)),
      el("td", {}, entry.actor), el("td", {}, entry.action), el("td", {}, entry.detail || "")))));
}

async function run(action) { try { await action(); await load(); say("saved"); } catch (error) { say(error.message, true); } }

function save(patch) { run(() => api("/admin/api/projects", "POST", Object.assign({ name: selected }, patch))); }

async function removeProject(name) {
  if (!confirm("Delete project “" + name + "”? Its configuration goes; the database it writes to is not touched.")) return;
  await run(() => api("/admin/api/projects/" + encodeURIComponent(name), "DELETE"));
}

async function removeTarget(projectName, target) {
  await run(() => api("/admin/api/projects/" + encodeURIComponent(projectName) + "/targets/" + encodeURIComponent(target), "DELETE"));
}

async function compact(name) {
  await run(() => api("/admin/api/projects/" + encodeURIComponent(name) + "/compact", "POST", {}));
  say("a compaction pass has been requested");
}

async function saveSection(p, key, form) {
  // The fields are read by the order they were laid out in renderOptions, which is the same order
  // the two lists below are written in. Reading them positionally is fragile, so renderOptions
  // tags every input with the property it stands for.
  const section = {};
  for (const input of form.querySelectorAll("input[data-property]")) {
    const property = input.getAttribute("data-property");
    section[property] = input.type === "checkbox" ? input.checked
      : input.value === "" ? null
      : property === "runAtHoursUtc"
        ? input.value.split(",").map(v => Number(v.trim())).filter(v => !Number.isNaN(v))
        : Number(input.value);
  }
  await run(() => api("/admin/api/projects", "POST", Object.assign({ name: p.name }, { [key]: section })));
}

async function addRule(p, form) {
  const inputs = form.querySelectorAll("input");
  const retention = JSON.parse(JSON.stringify(p.retention || {}));
  retention.rules = retention.rules || [];
  retention.rules.push({
    name: inputs[0].value || "rule",
    pattern: inputs[1].value || "*",
    rawRetentionMinutes: Number(inputs[2].value) || 1440,
    levels: (inputs[3].value || "").split(",").map(part => {
      const [bucket, days] = part.split(":").map(v => Number(v.trim()));
      return bucket && days ? { bucketMinutes: bucket, retentionDays: days } : null;
    }).filter(Boolean)
  });
  retention.enabled = inputs[4].checked;
  retention.minimumRawMinutes = Number(inputs[5].value) || 30;
  retention.tightenUnderPressure = inputs[6].checked;
  await run(() => api("/admin/api/projects", "POST", { name: p.name, retention }));
}

function dropRule(p, index) {
  const retention = JSON.parse(JSON.stringify(p.retention || {}));
  retention.rules.splice(index, 1);
  run(() => api("/admin/api/projects", "POST", { name: p.name, retention }));
}

async function saveHost() {
  const fields = [...app.querySelectorAll("fieldset")];
  const self = fields[0].querySelectorAll("input");
  const host = fields[1].querySelectorAll("input");
  await run(() => api("/admin/api/host", "POST", {
    selfHealth: { enabled: self[3].checked, url: self[0].value, intervalSeconds: Number(self[1].value), initialDelaySeconds: Number(self[2].value) },
    httpTimeoutSeconds: Number(host[0].value),
    unhealthyAfterConsecutiveFailures: Number(host[1].value),
    configPollSeconds: Number(host[2].value),
    watchdogPollSeconds: Number(host[3].value),
    watchdogStaleFactor: Number(host[4].value),
    sessionHours: Number(host[5].value),
    loginMaxAttempts: Number(host[6].value),
    loginLockMinutes: Number(host[7].value)
  }));
}

async function changePassword() {
  const inputs = app.querySelectorAll("fieldset")[2].querySelectorAll("input");
  await run(() => api("/admin/api/password", "POST", { currentPassword: inputs[0].value, newPassword: inputs[1].value }));
}

if (!SIGNED_IN) loginPage(); else load().catch(error => { app.append(el("p", { class: "bad" }, error.message)); });
</script>
</body>
</html>
""";
}