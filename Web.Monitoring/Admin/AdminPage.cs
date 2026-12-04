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
/// <para>
/// The look is a console rather than a form: a sidebar for the eight sections, cards for the
/// settings that belong together, a meter for the one number an operator checks first - how full
/// the database is - and a dark theme that follows the system. None of it is decoration. A panel
/// that is hard to read gets misread at three in the morning, and a misread monitor is worse than
/// no monitor.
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
<meta name="robots" content="noindex, nofollow">
<title>Monitoring</title>
<style>
  :root {
    color-scheme: dark light;
    --bg: #0d1117; --surface: #161b22; --surface-2: #1c232c; --line: #262d38; --line-soft: #1f2630;
    --text: #e6edf3; --muted: #919dab; --faint: #6b7785;
    --accent: #4d8dff; --accent-soft: #16273f; --ok: #3fb950; --warn: #d99a2b; --bad: #f0554d;
    --radius: 12px; --radius-sm: 8px;
    --shadow: 0 1px 2px rgba(0,0,0,.35), 0 10px 30px rgba(0,0,0,.22);
    --mono: ui-monospace, SFMono-Regular, "SF Mono", Menlo, Consolas, monospace;
  }
  @media (prefers-color-scheme: light) {
    :root {
      --bg: #f2f4f8; --surface: #ffffff; --surface-2: #f6f8fa; --line: #dfe4eb; --line-soft: #e8ecf1;
      --text: #1a2027; --muted: #5b6673; --faint: #8b95a1;
      --accent: #2563eb; --accent-soft: #e5edfd; --ok: #1a7f37; --warn: #9a6700; --bad: #cf222e;
      --shadow: 0 1px 2px rgba(16,24,40,.06), 0 8px 24px rgba(16,24,40,.07);
    }
  }
  * { box-sizing: border-box; }
  html, body { height: 100%; }
  body {
    margin: 0; background: var(--bg); color: var(--text);
    font: 14px/1.55 -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, "Helvetica Neue", Arial, sans-serif;
    -webkit-font-smoothing: antialiased;
  }
  h1, h2, h3 { margin: 0; font-weight: 650; letter-spacing: -.01em; }
  a { color: var(--accent); }
  .muted { color: var(--muted); }
  .tiny { font-size: 12px; }
  .mono { font-family: var(--mono); font-size: 12.5px; }
  .num { font-variant-numeric: tabular-nums; }
  .bad { color: var(--bad); } .good { color: var(--ok); } .warn { color: var(--warn); }

  /* ---------------------------------------------------------------- shell */
  .shell { display: grid; grid-template-columns: 264px minmax(0, 1fr); min-height: 100%; }
  .side {
    background: var(--surface); border-right: 1px solid var(--line);
    padding: 18px 14px; display: flex; flex-direction: column; gap: 18px;
    position: sticky; top: 0; height: 100vh; overflow-y: auto;
  }
  .brand { display: flex; align-items: center; gap: 10px; padding: 2px 6px; }
  .mark {
    width: 30px; height: 30px; border-radius: 9px; flex: 0 0 auto;
    background: linear-gradient(140deg, var(--accent), #7b5cff); color: #fff;
    display: grid; place-items: center; box-shadow: var(--shadow);
  }
  .brand b { font-size: 15px; letter-spacing: -.02em; }
  .brand span { display: block; font-size: 11px; color: var(--faint); font-weight: 500; }
  .nav-group { margin-top: 14px; }
  .nav-group > p {
    margin: 0 0 6px; padding: 0 8px; font-size: 10.5px; font-weight: 700;
    letter-spacing: .09em; text-transform: uppercase; color: var(--faint);
  }
  .nav-item {
    display: flex; align-items: center; gap: 10px; width: 100%; text-align: left;
    padding: 8px 10px; margin-bottom: 2px; border: 0; border-radius: var(--radius-sm);
    background: none; color: var(--muted); font: inherit; font-weight: 500; cursor: pointer;
    transition: background .12s, color .12s;
  }
  .nav-item:hover { background: var(--surface-2); color: var(--text); }
  .nav-item[aria-current="true"] { background: var(--accent-soft); color: var(--accent); font-weight: 600; }
  .nav-item .icon { opacity: .85; }
  .side-foot { margin-top: auto; padding-top: 14px; border-top: 1px solid var(--line-soft); }

  .main { padding: 26px 30px 60px; min-width: 0; }
  .wrap { max-width: 1080px; }
  .top { display: flex; align-items: flex-start; gap: 16px; flex-wrap: wrap; margin-bottom: 20px; }
  .top h1 { font-size: 21px; }
  .top .sub { margin: 4px 0 0; color: var(--muted); font-size: 13px; max-width: 62ch; }
  .top-right { margin-left: auto; display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }

  /* ---------------------------------------------------------------- pieces */
  .card {
    background: var(--surface); border: 1px solid var(--line); border-radius: var(--radius);
    padding: 18px; margin-bottom: 16px; box-shadow: var(--shadow);
  }
  .card > h3 { font-size: 13.5px; margin-bottom: 3px; }
  .card > .hint { margin: 0 0 14px; color: var(--muted); font-size: 12.5px; max-width: 76ch; }
  .card > h3 + .hint { margin-top: 0; }
  .grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(210px, 1fr)); gap: 14px 16px; }
  .span-2 { grid-column: 1 / -1; }
  @media (min-width: 700px) { .span-2 { grid-column: span 2; } }

  .field { display: block; min-width: 0; }
  .field > span { display: block; font-size: 12px; font-weight: 550; color: var(--muted); margin-bottom: 6px; }
  input[type=text], input[type=password], input[type=number], input:not([type]), select, textarea {
    font: inherit; color: var(--text); background: var(--surface-2);
    border: 1px solid var(--line); border-radius: var(--radius-sm);
    padding: 8px 10px; width: 100%; min-width: 0; transition: border-color .12s, box-shadow .12s;
  }
  input::placeholder, textarea::placeholder { color: var(--faint); }
  input:focus, select:focus, textarea:focus {
    outline: none; border-color: var(--accent); box-shadow: 0 0 0 3px var(--accent-soft);
  }
  input[readonly] { color: var(--muted); background: transparent; border-style: dashed; }
  input[type=number] { font-variant-numeric: tabular-nums; }
  input[type=number]::-webkit-outer-spin-button, input[type=number]::-webkit-inner-spin-button { -webkit-appearance: none; margin: 0; }
  input[type=number] { -moz-appearance: textfield; }
  select { appearance: none; background-image: linear-gradient(45deg, transparent 50%, var(--muted) 50%), linear-gradient(135deg, var(--muted) 50%, transparent 50%); background-position: calc(100% - 16px) 52%, calc(100% - 11px) 52%; background-size: 5px 5px, 5px 5px; background-repeat: no-repeat; padding-right: 30px; }

  input[type=checkbox] {
    appearance: none; -webkit-appearance: none; flex: 0 0 auto; margin: 0;
    width: 38px; height: 22px; border-radius: 999px; background: var(--line);
    position: relative; cursor: pointer; transition: background .15s;
  }
  input[type=checkbox]::after {
    content: ""; position: absolute; top: 3px; left: 3px; width: 16px; height: 16px;
    border-radius: 50%; background: #fff; transition: transform .15s; box-shadow: 0 1px 2px rgba(0,0,0,.3);
  }
  input[type=checkbox]:checked { background: var(--accent); }
  input[type=checkbox]:checked::after { transform: translateX(16px); }
  input[type=checkbox]:focus-visible { box-shadow: 0 0 0 3px var(--accent-soft); }
  .check { display: flex; align-items: center; gap: 10px; cursor: pointer; font-size: 13px; }
  .check > span { color: var(--text); }

  .btn {
    display: inline-flex; align-items: center; justify-content: center; gap: 7px;
    font: inherit; font-weight: 550; cursor: pointer; white-space: nowrap;
    border-radius: var(--radius-sm); padding: 8px 14px; border: 1px solid var(--line);
    background: var(--surface-2); color: var(--text); transition: background .12s, border-color .12s, transform .05s;
  }
  .btn:hover { border-color: var(--faint); }
  .btn:active { transform: translateY(1px); }
  .btn:focus-visible { outline: none; box-shadow: 0 0 0 3px var(--accent-soft); }
  .btn-primary { background: var(--accent); border-color: var(--accent); color: #fff; }
  .btn-primary:hover { background: #3d7bef; border-color: #3d7bef; }
  .btn-danger { background: none; border-color: color-mix(in srgb, var(--bad) 45%, transparent); color: var(--bad); }
  .btn-danger:hover { background: color-mix(in srgb, var(--bad) 12%, transparent); border-color: var(--bad); }
  .btn-ghost { background: none; }
  .btn-sm { padding: 5px 10px; font-size: 12.5px; }
  .btn[disabled] { opacity: .5; cursor: not-allowed; }
  .actions { display: flex; gap: 10px; align-items: center; flex-wrap: wrap; margin-top: 16px; }

  table.data { width: 100%; border-collapse: separate; border-spacing: 0; }
  table.data th {
    text-align: left; font-size: 10.5px; font-weight: 700; letter-spacing: .07em; text-transform: uppercase;
    color: var(--faint); padding: 0 12px 8px; border-bottom: 1px solid var(--line);
  }
  table.data td { padding: 10px 12px; border-bottom: 1px solid var(--line-soft); font-size: 13px; vertical-align: middle; }
  table.data tr:last-child td { border-bottom: 0; }
  table.data tbody tr:hover td { background: var(--surface-2); }
  table.data td.right, table.data th.right { text-align: right; }
  .empty { padding: 22px 4px; color: var(--muted); font-size: 13px; text-align: center; }

  .pill {
    display: inline-flex; align-items: center; gap: 6px; padding: 3px 9px; border-radius: 999px;
    font-size: 11.5px; font-weight: 600; background: var(--surface-2); border: 1px solid var(--line); color: var(--muted);
  }
  .pill::before { content: ""; width: 6px; height: 6px; border-radius: 50%; background: currentColor; }
  .pill-ok { color: var(--ok); border-color: color-mix(in srgb, var(--ok) 35%, transparent); background: color-mix(in srgb, var(--ok) 10%, transparent); }
  .pill-warn { color: var(--warn); border-color: color-mix(in srgb, var(--warn) 35%, transparent); background: color-mix(in srgb, var(--warn) 10%, transparent); }
  .pill-bad { color: var(--bad); border-color: color-mix(in srgb, var(--bad) 35%, transparent); background: color-mix(in srgb, var(--bad) 10%, transparent); }
  .pill-accent { color: var(--accent); border-color: color-mix(in srgb, var(--accent) 35%, transparent); background: var(--accent-soft); }

  .stat { display: flex; flex-direction: column; gap: 2px; }
  .stat b { font-size: 26px; font-weight: 650; letter-spacing: -.02em; font-variant-numeric: tabular-nums; }
  .stat .note { font-size: 12px; color: var(--muted); }

  .meter { height: 8px; border-radius: 999px; background: var(--surface-2); border: 1px solid var(--line); overflow: hidden; margin: 12px 0 8px; }
  .meter > i { display: block; height: 100%; border-radius: 999px; background: var(--accent); transition: width .4s ease; }
  .meter-scale { display: flex; justify-content: space-between; font-size: 11px; color: var(--faint); }

  .banner {
    display: flex; gap: 10px; align-items: flex-start; padding: 12px 14px; margin-bottom: 16px;
    border-radius: var(--radius-sm); font-size: 13px;
    background: color-mix(in srgb, var(--warn) 12%, transparent);
    border: 1px solid color-mix(in srgb, var(--warn) 40%, transparent); color: var(--text);
  }
  .banner-bad { background: color-mix(in srgb, var(--bad) 12%, transparent); border-color: color-mix(in srgb, var(--bad) 40%, transparent); }
  .banner .icon { flex: 0 0 auto; margin-top: 1px; color: var(--warn); }
  .banner-bad .icon { color: var(--bad); }

  .toast {
    position: fixed; right: 22px; bottom: 22px; z-index: 50; max-width: 420px;
    padding: 11px 15px; border-radius: var(--radius-sm); font-size: 13px; font-weight: 500;
    background: var(--surface); border: 1px solid var(--line); box-shadow: var(--shadow);
    display: none; gap: 9px; align-items: flex-start;
  }
  .toast.show { display: flex; animation: rise .18s ease-out; }
  .toast-good { border-color: color-mix(in srgb, var(--ok) 45%, transparent); }
  .toast-bad { border-color: color-mix(in srgb, var(--bad) 55%, transparent); }
  @keyframes rise { from { opacity: 0; transform: translateY(8px); } to { opacity: 1; transform: none; } }

  .icon { width: 16px; height: 16px; flex: 0 0 auto; }
  .icon svg { width: 100%; height: 100%; display: block; }

  /* ---------------------------------------------------------------- sign-in */
  .auth { min-height: 100vh; display: grid; place-items: center; padding: 24px; }
  .auth-card { width: 100%; max-width: 380px; }
  .auth-card .brand { justify-content: center; margin-bottom: 22px; }
  .auth-card .card { padding: 24px; }
  .auth-note { text-align: center; color: var(--faint); font-size: 12px; margin-top: 16px; }

  @media (max-width: 880px) {
    .shell { grid-template-columns: 1fr; }
    .side { position: static; height: auto; border-right: 0; border-bottom: 1px solid var(--line); }
    .side nav { display: flex; gap: 6px; overflow-x: auto; padding-bottom: 4px; }
    .nav-group { margin-top: 0; }
    .nav-group > p { display: none; }
    .nav-item { width: auto; white-space: nowrap; }
    .side-foot { margin-top: 0; }
    .main { padding: 20px 16px 48px; }
    .top-right { margin-left: 0; }
  }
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
    if (value === null || value === undefined || value === false) continue;
    if (key === "class") node.className = value;
    else if (key === "html") node.innerHTML = value;
    // A function is a handler, not an attribute. setAttribute would stringify it and the browser
    // would compile that text as the body of the handler - so "onclick: signIn" became a
    // declaration that was never called, and "() => save()" became an expression that was
    // evaluated and thrown away. Every button on the page would have looked right and done
    // nothing at all.
    else if (typeof value === "function") node[key] = value;
    else node.setAttribute(key, value === true ? "" : value);
  }
  for (const child of children.flat()) {
    if (child === null || child === undefined || child === false) continue;
    node.append(child.nodeType ? child : document.createTextNode(String(child)));
  }
  return node;
};

// Sixteen-pixel line icons, inlined so the page stays one file. Stroke inherits from the
// surrounding text, which is what lets a nav item tint its icon when it is selected.
const PATHS = {
  box: "M3 7.5 12 3l9 4.5v9L12 21l-9-4.5v-9Z M3 7.5 12 12l9-4.5 M12 12v9",
  target: "M12 3v3 M12 18v3 M3 12h3 M18 12h3 M12 7a5 5 0 1 0 0 10 5 5 0 0 0 0-10Z",
  layers: "M12 3 3 7.5 12 12l9-4.5L12 3Z M3 12l9 4.5 9-4.5 M3 16.5 12 21l9-4.5",
  database: "M12 3c4.4 0 8 1.1 8 2.5S16.4 8 12 8 4 6.9 4 5.5 7.6 3 12 3Z M4 5.5v13C4 19.9 7.6 21 12 21s8-1.1 8-2.5v-13 M4 12c0 1.4 3.6 2.5 8 2.5s8-1.1 8-2.5",
  gauge: "M12 20a8 8 0 1 1 8-8 M12 12l4.5-3.5",
  broom: "M13 3 8 8 M6 13l5-5 5 5-5 5-5-5Z M4 20h6",
  server: "M4 5h16v5H4z M4 14h16v5H4z M7.5 7.5h.01 M7.5 16.5h.01",
  list: "M8 6h13 M8 12h13 M8 18h13 M3.5 6h.01 M3.5 12h.01 M3.5 18h.01",
  plus: "M12 5v14 M5 12h14",
  out: "M15 4h3a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2h-3 M10 16l-4-4 4-4 M6 12h10",
  alert: "M12 4 2.5 20h19L12 4Z M12 10v4 M12 17h.01",
  check: "M4 12.5 9 17.5 20 6.5",
  trash: "M4 7h16 M9 7V5h6v2 M6 7l1 13h10l1-13"
};

const icon = (name, cls) => el("span", {
  class: "icon" + (cls ? " " + cls : ""),
  "aria-hidden": "true",
  html: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="' + PATHS[name] + '"/></svg>'
});

const SECTIONS = [
  { group: "Project", items: [
    { key: "project", label: "Overview", icon: "box", title: "Project", sub: "Which application this is, where its own database lives, and whether it is being watched at all." },
    { key: "probes", label: "Probes", icon: "target", title: "Probes", sub: "What is scraped for metrics and what is asked for health, how often, and under which label each row is stored." }
  ] },
  { group: "Storage", items: [
    { key: "retention", label: "Retention", icon: "layers", title: "Retention", sub: "How long raw rows are kept before they are summarised, and how long each summary layer is kept." },
    { key: "capacity", label: "Capacity", icon: "gauge", title: "Capacity", sub: "How full the database is right now, and the ladder that decides what happens as it fills." },
    { key: "storage", label: "Writing", icon: "database", title: "Writing", sub: "How rows are batched into the database: how big a transaction may be, how long a command may take, and how long the run log is kept." },
    { key: "compaction", label: "Compaction", icon: "broom", title: "Compaction", sub: "When raw rows are folded into the summaries that the dashboard reads." }
  ] },
  { group: "System", items: [
    { key: "host", label: "Host", icon: "server", title: "Host", sub: "Timeouts, the watchdog, sign-in limits, and the password of this panel." },
    { key: "activity", label: "Activity", icon: "list", title: "Activity", sub: "Every change made through this panel, who made it, and when." }
  ] }
];

const findSection = key => SECTIONS.flatMap(g => g.items).find(item => item.key === key);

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

let toastTimer = 0;

function say(text, bad) {
  const node = document.getElementById("message");
  if (!node) return;

  clearTimeout(toastTimer);

  if (!text) {
    node.textContent = "";
    node.className = "toast";
    return;
  }

  node.textContent = "";
  node.className = "toast show " + (bad ? "toast-bad" : "toast-good");
  node.append(icon(bad ? "alert" : "check"), document.createTextNode(text));

  // A failure stays until the next action; a confirmation gets out of the way on its own.
  if (!bad) toastTimer = setTimeout(() => say(""), 4000);
}

function project() { return (state?.projects || []).find(p => p.name === selected); }

function field(label, value, attrs = {}, property) {
  const input = el("input", Object.assign({ value: value ?? "" }, attrs));
  if (property) input.setAttribute("data-property", property);
  return el("label", { class: "field" }, el("span", {}, label), input);
}

function number(label, value, attrs = {}, property) {
  return field(label, value, Object.assign({ type: "number" }, attrs), property);
}

function check(label, value, property) {
  const box = el("input", { type: "checkbox" });
  box.checked = !!value;
  if (property) box.setAttribute("data-property", property);
  return el("label", { class: "check" }, box, el("span", {}, label));
}

function card(title, hint, ...children) {
  return el("div", { class: "card" },
    title ? el("h3", {}, title) : null,
    hint ? el("p", { class: "hint" }, hint) : null,
    ...children);
}

function stat(label, value, note, tone) {
  return el("div", { class: "stat" },
    el("span", { class: "tiny muted" }, label),
    el("b", { class: tone || "" }, value),
    note ? el("span", { class: "note" }, note) : null);
}

function pill(text, tone) {
  return el("span", { class: "pill" + (tone ? " pill-" + tone : "") }, text);
}

function pillRow(text, tone) {
  return el("span", { class: "pill" + (tone ? " pill-" + tone : "") }, text);
}

function loginPage() {
  app.append(
    el("div", { class: "auth" },
      el("div", { class: "auth-card" },
        el("div", { class: "brand" },
          el("span", { class: "mark", html: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:17px;height:17px"><path d="M3 12h4l2.5-6 4 12 2.5-6h5"/></svg>' }),
          el("div", {}, el("b", {}, "Monitoring"), el("span", {}, "admin console"))),
        card(null, null,
          el("p", { class: "hint" }, ADMIN_ENABLED
            ? "Sign in to change what this monitor watches, how long it keeps the history, and how much room it uses."
            : "The admin panel is switched off in configuration."),
          field("Username", USERNAME, { autocomplete: "username" }, "username"),
          el("div", { style: "height:12px" }),
          field("Password", "", { type: "password", autocomplete: "current-password" }, "password"),
          el("div", { class: "actions" },
            el("button", { class: "btn btn-primary", style: "width:100%", onclick: signIn }, "Sign in"))),
        el("p", { class: "auth-note" }, ADMIN_ENABLED ? "" : "Set Monitoring:Admin:Enabled to turn it on."),
        el("div", { id: "message", class: "toast" }))));

  const username = app.querySelector('input[autocomplete="username"]');
  if (username) username.focus();
}

async function signIn(event) {
  event.preventDefault();

  const username = app.querySelector('input[autocomplete="username"]');
  const password = app.querySelector('input[autocomplete="current-password"]');

  try {
    await api("/admin/api/login", "POST", { username: username?.value ?? "", password: password?.value ?? "" });
    location.reload();
  } catch (error) { say(error.message, true); }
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
  if (!state) {
    app.append(el("div", { class: "auth" }, el("p", { class: "muted" }, "Loading…")));
    return;
  }

  const current = findSection(section) || findSection("project");

  app.append(el("div", { class: "shell" }, sideBar(), mainFrame(current)));
}

function sideBar() {
  const nav = el("nav", {});

  for (const group of SECTIONS) {
    nav.append(el("div", { class: "nav-group" },
      el("p", {}, group.group),
      group.items.map(item => el("button", {
        class: "nav-item",
        "aria-current": item.key === section ? "true" : "false",
        onclick: () => { section = item.key; if (item.key !== "project") creating = false; render(); }
      }, icon(item.icon), el("span", {}, item.label)))));
  }

  if (state.projects.length > 0) {
    nav.append(el("div", { class: "nav-group" },
      el("p", {}, "Watching"),
      el("select", {
        "aria-label": "Project",
        onchange: event => { selected = event.target.value; creating = false; section = "project"; render(); }
      }, state.projects.map(p => el("option", { value: p.name, selected: p.name === selected ? "true" : null }, p.name))),
      el("button", {
        class: "nav-item",
        "aria-current": creating ? "true" : "false",
        onclick: () => { creating = true; section = "project"; render(); }
      }, icon("plus"), el("span", {}, "New project"))));
  }

  return el("aside", { class: "side" },
    el("div", { class: "brand" },
      el("span", { class: "mark", html: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="width:17px;height:17px"><path d="M3 12h4l2.5-6 4 12 2.5-6h5"/></svg>' }),
      el("div", {}, el("b", {}, "Monitoring"), el("span", {}, "admin console"))),
    nav,
    el("div", { class: "side-foot" },
      el("div", { style: "display:flex;gap:8px;align-items:center;justify-content:space-between" },
        el("span", { class: "tiny muted" }, USERNAME || "signed in"),
        el("button", { class: "btn btn-ghost btn-sm", title: "Sign out", onclick: signOut }, icon("out")))));
}

function mainFrame(current) {
  const main = el("main", { class: "main" }, el("div", { class: "wrap" }));
  const wrap = main.firstChild;

  wrap.append(el("div", { class: "top" },
    el("div", {},
      el("h1", {}, creating ? "New project" : (current?.title || "Monitoring")),
      el("p", { class: "sub" }, creating
        ? "A project is one monitored application with its own database, its own probes and its own retention rules."
        : (current?.sub || ""))),
    el("div", { class: "top-right" },
      pill(state.projects.length + (state.projects.length === 1 ? " project" : " projects"), "accent"),
      pill(state.runningProbes + " probes running"))));

  if (!USING_DB) {
    wrap.append(el("div", { class: "banner banner-bad" }, icon("alert"),
      el("div", {}, el("b", {}, "The configuration database is unavailable."),
        el("div", { class: "tiny muted" }, "This page is read-only: nothing changed here will be remembered. " + DB_PATH))));
  }

  wrap.append(el("div", { id: "message", class: "toast" }));

  if (creating) { renderNewProject(wrap); return main; }
  if (section === "activity") { renderActivity(wrap); return main; }
  if (section === "host") { renderHost(wrap); return main; }

  if (!selected) {
    wrap.append(card(null, null,
      el("p", { class: "empty" }, "No project is configured yet."),
      el("div", { class: "actions", style: "justify-content:center" },
        el("button", { class: "btn btn-primary", onclick: () => { creating = true; render(); } }, icon("plus"), "New project"))));
    return main;
  }

  const current2 = project();
  if (section === "project") renderProject(wrap, current2);
  if (section === "probes") renderProbes(wrap, current2);
  if (section === "retention") renderRetention(wrap, current2);
  if (section === "capacity") renderCapacity(wrap, current2);
  if (section === "storage") renderStorage(wrap, current2);
  if (section === "compaction") renderCompaction(wrap, current2);

  return main;
}

function renderNewProject(wrap) {
  const name = el("input", { value: "", placeholder: "my-project" });
  const connectionString = el("input", { placeholder: "Server=localhost,1433;Database=Monitoring;User Id=...;Password=...;TrustServerCertificate=True" });
  const enabled = el("input", { type: "checkbox" }); enabled.checked = true;
  const sortOrder = el("input", { type: "number", value: 0 });

  wrap.append(card("New project",
    "The monitor never connects to an application's own database - this connection string is the monitor's own store for its metric and health rows.",
    el("div", { class: "banner" }, icon("alert"),
      el("div", {}, el("b", {}, "Create the database first."),
        el("div", { class: "tiny muted" }, "The monitor creates the tables inside it, never the database itself, so a connection string naming a database that does not exist will fail every write."))),
    el("div", { class: "grid" },
      el("label", { class: "field" }, el("span", {}, "Name"), name),
      number("Sort order", 0, {}, "sortOrder"),
      el("label", { class: "field span-2" }, el("span", {}, "Connection string"), connectionString),
      el("label", { class: "check span-2" }, enabled, el("span", {}, "Watch this project as soon as it is saved"))),
    el("div", { class: "actions" },
      el("button", { class: "btn btn-primary", onclick: () => createProject(name, connectionString, enabled, sortOrder) }, icon("plus"), "Create project"),
      el("button", { class: "btn btn-ghost", onclick: () => { creating = false; render(); } }, "Cancel"))));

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

function renderProject(wrap, p) {
  const name = el("input", { value: p.name, readonly: "readonly" });
  const database = el("input", { value: p.database, readonly: "readonly" });
  const connectionString = el("input", { placeholder: "leave blank to keep the current one" });
  const enabled = el("input", { type: "checkbox" }); enabled.checked = !!p.enabled;
  const sortOrder = el("input", { type: "number", value: p.sortOrder ?? 0 });

  const capacity = p.storageState?.capacity;

  wrap.append(card(null, null,
    el("div", { class: "grid" },
      stat("Fill", capacity ? (capacity.usedPercentOfMax ?? 0).toFixed(1) + "%" : "—", capacity?.level || "not measured yet"),
      stat("Database", (capacity?.usedMb ?? 0).toFixed(0) + " MB", "of " + ((capacity?.maxMb ?? 0).toFixed(0)) + " MB"),
      stat("Health targets", String((p.healthTargets || []).length), (p.healthTargets || []).filter(t => t.enabled !== false).length + " enabled"),
      stat("Refused writes", String(p.storageState?.writeFaults ?? 0), p.storageState?.metricWritesPaused ? "metric writes paused" : "writing normally"))));

  wrap.append(card("Project", "The name is how every row this project writes is attributed. The database is read from the connection string.",
    el("div", { class: "grid" },
      el("label", { class: "field" }, el("span", {}, "Name"), name),
      el("label", { class: "field" }, el("span", {}, "Database"), database),
      el("label", { class: "field span-2" }, el("span", {}, "Connection string"), connectionString),
      number("Sort order", p.sortOrder ?? 0, {}, "sortOrder"),
      el("label", { class: "check span-2" }, enabled, el("span", {}, "Watch this project"))),
    el("div", { class: "actions" },
      el("button", {
        class: "btn btn-primary",
        onclick: () => save({
          name: p.name,
          enabled: enabled.checked,
          sortOrder: Number(sortOrder.value) || 0,
          connectionString: connectionString.value.trim() || null
        })
      }, icon("check"), "Save"))));

  wrap.append(card("Danger zone", "Deleting a project removes its configuration. The database it wrote to is never touched.",
    el("div", { class: "actions", style: "margin-top:0" },
      el("button", { class: "btn btn-danger", onclick: () => removeProject(p.name) }, icon("trash"), "Delete this project"))));
}

function renderProbes(wrap, p) {
  wrap.append(card("Metrics scrape",
    "One scrape per interval. The URL must answer with Prometheus text; a protected endpoint needs the token.",
    probeFields(p.metricProbe, "metric")));

  const targets = p.healthTargets || [];

  wrap.append(card("Health targets",
    "One row per attempt in this project's HealthChecks table, stored under the target's name. Give each a short name - the name is a label, not an address.",
    targets.length === 0
      ? el("p", { class: "empty" }, "No health target is configured yet.")
      : el("table", { class: "data" },
        el("thead", {}, el("tr", {},
          el("th", {}, "Name"), el("th", {}, "Url"), el("th", { class: "right" }, "Interval"),
          el("th", { class: "right" }, "Delay"), el("th", {}, "Enabled"), el("th", {}))),
        el("tbody", {}, targets.map(t => el("tr", {},
          el("td", {}, el("b", {}, t.target)),
          el("td", { class: "mono" }, t.url || "—"),
          el("td", { class: "right num" }, t.intervalSeconds + "s"),
          el("td", { class: "right num" }, t.initialDelaySeconds + "s"),
          el("td", {}, t.enabled === false ? pill("off") : pill("on", "ok")),
          el("td", { class: "right" },
            el("button", { class: "btn btn-danger btn-sm", onclick: () => removeTarget(p.name, t.target) }, "delete"))))))));

  wrap.append(card("Add a health target",
    "Vary the initial delay between targets so they do not all ask their site for a health report at the same moment.",
    probeFields({ enabled: true, url: "", target: "", intervalSeconds: 60, initialDelaySeconds: 0 }, "target", p.name)));
}

function probeFields(probe, kind, projectName) {
  const form = el("div", { class: "grid" });
  const url = projectName
    ? "/admin/api/projects/" + encodeURIComponent(projectName) + "/targets"
    : "/admin/api/projects/" + encodeURIComponent(selected);

  const tagged = (label, input, property) => {
    input.setAttribute("data-property", property);
    form.append(el("label", { class: "field" }, el("span", {}, label), input));
  };

  if (kind === "target") {
    const name = el("input", { value: probe.target || "", placeholder: "api" });
    tagged("Name stored with every row", name, "target");
  }

  tagged("Url", el("input", { value: probe.url || "", placeholder: "https://example.com/health" }), "url");

  if (kind === "metric") {
    tagged("Token", el("input", { value: probe.hasToken ? MASK : "", placeholder: probe.hasToken ? "unchanged" : "optional" }), "token");
  }

  tagged("Interval (seconds)", el("input", { type: "number", value: probe.intervalSeconds ?? 60 }), "intervalSeconds");
  tagged("Initial delay (seconds)", el("input", { type: "number", value: probe.initialDelaySeconds ?? 0 }), "initialDelaySeconds");

  const enabled = el("input", { type: "checkbox" });
  enabled.checked = probe.enabled !== false;
  enabled.setAttribute("data-property", "enabled");
  form.append(el("label", { class: "check" }, enabled, el("span", {}, "Enabled")));

  form.append(el("div", { class: "actions span-2" },
    el("button", { class: "btn btn-primary", onclick: () => saveProbe(selected, url, kind, form) }, icon("check"), "Save")));

  return form;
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

const TEXT_PROPERTIES = ["url", "target", "token", "name", "pattern", "levels", "runAtHoursUtc"];

// Reads every tagged input under root exactly as the operator left it: no conversion, no
// rounding, no guess. Conversion happens in the caller, where it is known what the field means.
function readRaw(root) {
  const values = {};
  for (const input of root.querySelectorAll("input[data-property]")) {
    values[input.getAttribute("data-property")] = input.type === "checkbox" ? input.checked : input.value;
  }
  return values;
}

function readTagged(form) {
  const body = {};
  for (const [property, value] of Object.entries(readRaw(form))) {
    body[property] = typeof value === "boolean" ? value
      : TEXT_PROPERTIES.includes(property) ? value.trim()
      : Number(value);
  }
  return body;
}

function renderRetention(wrap, p) {
  const rules = (p.retention?.rules || []);

  wrap.append(card("Rules",
    rules.length === 0
      ? "No rules are stored, so the built-in defaults are in force: they match the shapes a typical API exposes."
      : "The first rule that matches a metric owns it, so the catch-all “*” belongs last.",
    rules.length === 0
      ? el("p", { class: "empty" }, "Using the built-in defaults.")
      : el("table", { class: "data" },
        el("thead", {}, el("tr", {},
          el("th", {}, "Name"), el("th", {}, "Pattern"), el("th", { class: "right" }, "Raw"),
          el("th", {}, "Layers"), el("th", {}))),
        el("tbody", {}, rules.map((rule, index) => el("tr", {},
          el("td", {}, el("b", {}, rule.name)),
          el("td", { class: "mono" }, rule.pattern),
          el("td", { class: "right num" }, String(rule.rawRetentionMinutes) + "m"),
          el("td", { class: "mono tiny" }, (rule.levels || []).map(l => l.bucketMinutes + "m/" + l.retentionDays + "d").join(", ") || "—"),
          el("td", { class: "right" },
            el("button", { class: "btn btn-danger btn-sm", onclick: () => dropRule(p, index) }, "delete"))))))));

  wrap.append(card("Add a rule", "A pattern is matched against the metric name; the first match wins.",
    field("Name", "", {}, "name"),
    field("Pattern", "", { placeholder: "*_business_*" }, "pattern"),
    number("Raw retention (minutes)", 1440, {}, "rawRetentionMinutes"),
    field("Layers", "", { placeholder: "5:14, 60:90, 1440:365" }, "levels"),
    el("p", { class: "hint" }, "Layers, as “bucketMinutes:days,…” — each must be a whole multiple of the one before it."),
    number("Minimum raw minutes", p.retention?.minimumRawMinutes ?? 30, {}, "minimumRawMinutes"),
    el("div", { class: "grid span-2" },
      check("Retention is on", p.retention?.enabled !== false, "enabled"),
      check("Tighten under pressure", p.retention?.tightenUnderPressure !== false, "tightenUnderPressure")),
    el("div", { class: "actions" },
      el("button", { class: "btn btn-primary", onclick: event => addRule(p, event.currentTarget.closest(".card")) }, icon("plus"), "Add rule"))));
}

async function addRule(p, cardElement) {
  const values = readTagged(cardElement);
  const retention = JSON.parse(JSON.stringify(p.retention || {}));
  retention.rules = retention.rules || [];
  retention.rules.push({
    name: values.name || "rule",
    pattern: values.pattern || "*",
    rawRetentionMinutes: Number(values.rawRetentionMinutes) || 1440,
    levels: (values.levels || "").split(",").map(part => {
      const [bucket, days] = part.split(":").map(v => Number(v.trim()));
      return bucket && days ? { bucketMinutes: bucket, retentionDays: days } : null;
    }).filter(Boolean)
  });
  retention.enabled = values.enabled === undefined ? true : values.enabled;
  retention.minimumRawMinutes = Number(values.minimumRawMinutes) || 30;
  retention.tightenUnderPressure = values.tightenUnderPressure === undefined ? true : values.tightenUnderPressure;

  await run(() => api("/admin/api/projects", "POST", { name: p.name, retention }));
}

function renderStorage(wrap, p) {
  renderOptions(wrap, p, "storage", [
    ["SpanMinutes", "Span (minutes)"], ["MaxSpanMinutes", "Maximum span (minutes)"],
    ["MaxRowsPerTransaction", "Maximum rows per transaction"], ["MaxSpansPerPass", "Maximum spans per pass"],
    ["SpanPauseMilliseconds", "Pause between spans (ms)"], ["EmergencyBatchRows", "Emergency batch rows"],
    ["CommandTimeoutSeconds", "Command timeout (seconds)"], ["RunLogRetentionDays", "Run log retention (days)"]
  ], [["deduplicatePayloads", "Deduplicate health payloads"]]);
}

function renderCapacity(wrap, p) {
  const s = p.storageState;
  const capacity = p.capacity || {};
  const percent = s?.capacity ? (s.capacity.usedPercentOfMax ?? 0) : null;
  const level = s?.capacity?.level || "unknown";

  const tone = level === "emergency" || level === "health-only" ? "bad"
    : level === "trim" ? "warn"
    : level === "compact-early" ? "accent"
    : level === "normal" ? "ok" : "";

  wrap.append(card("Database right now",
    "Measured from the database itself on every poll. Nothing here is a configured size: the budget is whatever the file is allowed to grow to.",
    el("div", { class: "grid" },
      el("div", { class: "span-2" },
        el("div", { style: "display:flex;align-items:baseline;gap:10px" },
          el("b", { style: "font-size:34px;font-variant-numeric:tabular-nums;letter-spacing:-.02em" }, percent === null ? "—" : percent.toFixed(1) + "%"),
          pill(level, tone),
          el("span", { class: "tiny muted" }, (s?.capacity?.usedMb ?? 0).toFixed(0) + " MB of " + ((s?.capacity?.maxMb ?? 0).toFixed(0)) + " MB")),
        el("div", { class: "meter" }, el("i", { style: "width:" + Math.min(100, percent || 0) + "%;background:var(--" + (tone === "accent" ? "accent" : tone) + ")" })),
        el("div", { class: "meter-scale" },
          el("span", {}, "0%"), el("span", {}, "trim " + (capacity.trimPercent ?? 85) + "%"),
          el("span", {}, "health-only " + (capacity.healthOnlyPercent ?? 93) + "%"), el("span", {}, "100%"))),
      stat("Refused writes", String(s?.writeFaults ?? 0), s?.metricWritesPaused ? "metric writes paused" : "writing normally"),
      stat("Last pass", s?.lastCompaction ? s.lastCompaction.status : "—", s?.lastCompaction?.trigger || "no pass yet"))),
    el("div", { class: "actions" },
      el("button", { class: "btn btn-primary", onclick: () => compact(p.name) }, icon("broom"), "Compact now")));

  const ladder = el("div", { class: "grid" });
  const ladderFields = [
    ["budgetTargetPercent", "Budget target %"], ["compactEarlyPercent", "Compact early %"],
    ["trimPercent", "Trim %"], ["healthOnlyPercent", "Health only %"], ["emergencyPercent", "Emergency %"],
    ["pollMinutes", "Poll (minutes)"], ["maxDatabaseSizeMb", "Maximum database size (MB)"],
    ["emergencyMaxBatchesPerCycle", "Emergency batches per cycle"]
  ];

  for (const [property, label] of ladderFields) {
    ladder.append(number(label, capacity[property] ?? "", {}, property));
  }

  const enabled = el("input", { type: "checkbox" });
  enabled.checked = capacity.enabled !== false;
  enabled.setAttribute("data-property", "enabled");
  ladder.append(el("label", { class: "check" }, enabled, el("span", {}, "The ladder is running")));
  ladder.append(el("div", { class: "actions span-2" },
    el("button", { class: "btn btn-primary", onclick: () => saveSection(p, "capacity", ladder) }, icon("check"), "Save")));

  wrap.append(card("The ladder",
    "Five rungs. As the database fills, the monitor stops doing expensive things first and deletes oldest-first last. A number left blank falls back to whatever the file allows.",
    ladder));
}

function renderCompaction(wrap, p) {
  renderOptions(wrap, p, "compaction", [
    ["PollMinutes", "Poll (minutes)"], ["MinIntervalMinutes", "Minimum interval (minutes)"],
    ["ShrinkMinimumDeletedRows", "Shrink after this many deleted rows"], ["PassTimeoutSeconds", "Pass timeout (seconds)"]
  ], [["enabled", "Enabled"], ["triggerOnCapacity", "Trigger on capacity"], ["shrinkAfterCompaction", "Shrink the file after a pass"]],
    "runAtHoursUtc");
}

const OPTION_TITLES = {
  storage: ["Writing", "Batching decides how much pressure a scrape puts on the database. Lower the rows per transaction if a write is refused for lack of room."],
  compaction: ["Compaction", "Folding raw rows into the summaries the dashboard reads. Left alone, this is what keeps a year of history readable in a few megabytes."]
};

function renderOptions(wrap, p, key, numbers, flags, arrayKey) {
  const source = p[key] || {};
  const form = el("div", { class: "grid" });

  const tagged = (label, input, property) => {
    input.setAttribute("data-property", property);
    form.append(el("label", { class: "field" }, el("span", {}, label), input));
  };

  for (const [property, label] of numbers) {
    tagged(label, el("input", { type: "number", value: source[property] ?? "" }), property);
  }

  if (arrayKey) {
    tagged("Run at these UTC hours (comma separated)", el("input", { value: (source[arrayKey] || []).join(", "), placeholder: "2, 8, 14, 20" }), arrayKey);
  }

  for (const [property, label] of flags) {
    const input = el("input", { type: "checkbox" });
    input.checked = !!source[property];
    tagged(label, input, property);
  }

  form.append(el("div", { class: "actions span-2" },
    el("button", { class: "btn btn-primary", onclick: () => saveSection(p, key, form) }, icon("check"), "Save")));

  const [title, hint] = OPTION_TITLES[key] || [key, null];
  wrap.append(card(title, hint, form));
}

function renderHost(wrap) {
  const host = state.host || {};
  const self = host.selfHealth || {};

  wrap.append(card("Self health",
    "This host asks its own /health on an interval. It proves the monitor is actually listening, which a state object alone cannot.",
    el("div", { class: "grid" },
      field("Url", self.url || "", {}, "url"),
      number("Interval (seconds)", self.intervalSeconds ?? 60, {}, "intervalSeconds"),
      number("Initial delay (seconds)", self.initialDelaySeconds ?? 10, {}, "initialDelaySeconds"),
      el("label", { class: "check" }, checkbox("selfEnabled", self.enabled !== false), el("span", {}, "Enabled")))));

  wrap.append(card("Host", "How hard the monitor tries before it gives up on a target, and how fast it notices a loop that has stopped.",
    el("div", { class: "grid" },
      number("HTTP timeout (seconds)", host.httpTimeoutSeconds ?? 15, {}, "httpTimeoutSeconds"),
      number("Unhealthy after N failures", host.unhealthyAfterConsecutiveFailures ?? 3, {}, "unhealthyAfterConsecutiveFailures"),
      number("Configuration poll (seconds)", host.configPollSeconds ?? 20, {}, "configPollSeconds"),
      number("Watchdog poll (seconds)", host.watchdogPollSeconds ?? 60, {}, "watchdogPollSeconds"),
      number("Watchdog stale factor", host.watchdogStaleFactor ?? 4, {}, "watchdogStaleFactor"),
      number("Session hours", host.sessionHours ?? 12, {}, "sessionHours"),
      number("Login attempts before lock", host.loginMaxAttempts ?? 5, {}, "loginMaxAttempts"),
      number("Lock minutes", host.loginLockMinutes ?? 15, {}, "loginLockMinutes")),
    el("div", { class: "actions" },
      el("button", { class: "btn btn-primary", onclick: () => saveHost() }, icon("check"), "Save"))));

  wrap.append(card("Password",
    "The generated one was printed once at start-up. Changing it here does not restart anything.",
    el("div", { class: "grid" },
      field("Current password", "", { type: "password", autocomplete: "current-password" }, "currentPassword"),
      field("New password (at least 8 characters)", "", { type: "password", autocomplete: "new-password" }, "newPassword")),
    el("div", { class: "actions" },
      el("button", { class: "btn btn-primary", onclick: () => changePassword() }, icon("check"), "Change password"))));
}

function checkbox(property, checked) {
  const box = el("input", { type: "checkbox" });
  box.checked = !!checked;
  box.setAttribute("data-property", property);
  return box;
}

function renderActivity(wrap) {
  const entries = state.audit || [];

  wrap.append(card("Audit log",
    "Newest first. Every change made through this panel is recorded here with the account that made it.",
    entries.length === 0
      ? el("p", { class: "empty" }, "Nothing has been changed through the panel yet.")
      : el("table", { class: "data" },
        el("thead", {}, el("tr", {},
          el("th", {}, "When (UTC)"), el("th", {}, "Who"), el("th", {}, "What"), el("th", {}, "Detail"))),
        el("tbody", {}, entries.map(entry => el("tr", {},
          el("td", { class: "mono tiny" }, (entry.atUtc || "").replace("T", " ").slice(0, 19)),
          el("td", {}, entry.actor),
          el("td", {}, pill(entry.action, entry.action.includes("failed") || entry.action.includes("deleted") ? "warn" : "")),
          el("td", { class: "muted tiny" }, entry.detail || "")))))));
}

async function run(action) {
  try { await action(); await load(); say("saved"); }
  catch (error) { say(error.message, true); }
}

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
  // Every input is tagged with the property it stands for, so the layout can change without
  // changing what gets posted. Reading a form by the order its fields were laid out in is how a
  // re-styled panel quietly starts saving the wrong value into the wrong setting.
  const body = {};

  for (const [property, value] of Object.entries(readRaw(form))) {
    body[property] = property === "runAtHoursUtc"
      ? String(value).split(",").map(v => Number(v.trim())).filter(v => !Number.isNaN(v))
      : typeof value === "boolean" ? value
      : String(value).trim() === "" ? null
      : Number(value);
  }

  await run(() => api("/admin/api/projects", "POST", Object.assign({ name: p.name }, { [key]: body })));
}

function dropRule(p, index) {
  const retention = JSON.parse(JSON.stringify(p.retention || {}));
  retention.rules.splice(index, 1);
  run(() => api("/admin/api/projects", "POST", { name: p.name, retention }));
}

async function saveHost() {
  const values = readRaw(app);

  await run(() => api("/admin/api/host", "POST", {
    selfHealth: {
      enabled: !!values.selfEnabled,
      url: values.url ?? "",
      intervalSeconds: Number(values.intervalSeconds) || 60,
      initialDelaySeconds: Number(values.initialDelaySeconds) || 0
    },
    httpTimeoutSeconds: Number(values.httpTimeoutSeconds) || 15,
    unhealthyAfterConsecutiveFailures: Number(values.unhealthyAfterConsecutiveFailures) || 3,
    configPollSeconds: Number(values.configPollSeconds) || 20,
    watchdogPollSeconds: Number(values.watchdogPollSeconds) || 60,
    watchdogStaleFactor: Number(values.watchdogStaleFactor) || 4,
    sessionHours: Number(values.sessionHours) || 12,
    loginMaxAttempts: Number(values.loginMaxAttempts) || 5,
    loginLockMinutes: Number(values.loginLockMinutes) || 15
  }));
}

async function changePassword() {
  const values = readRaw(app);
  await run(() => api("/admin/api/password", "POST", {
    currentPassword: values.currentPassword ?? "",
    newPassword: values.newPassword ?? ""
  }));
}

if (!SIGNED_IN) loginPage(); else load().catch(error => { app.append(el("p", { class: "bad" }, error.message)); });
</script>
</body>
</html>
""";
}