/*
   The admin console.

   It draws one thing: the section the operator is looking at. The document, the navigation, the
   project list and the words above them are already on the page, rendered by Razor from the same
   list the server uses for its own logging - so this file never has to know what a section is
   called, only what to put inside it.

   Everything it shows comes from /admin/api/state after the page has loaded, and it is refetched
   after every save. A number drawn from the page load would be a number that was true a moment
   ago, and on a monitor that is the difference between "the database is 40% full" and "the
   database is 97% full".

   Every input is read by the property it is tagged with, never by the order it was laid out in.
   Reading a form positionally is how a re-styled panel quietly starts saving the wrong number into
   the wrong setting, with nothing on the page to show it.
*/

const MASK = "********";

const root = document.getElementById("console");

const config = {
    csrf: root?.dataset.csrf ?? "",
    signedIn: root?.dataset.signedIn === "true",
    username: root?.dataset.username ?? "",
    dbPath: root?.dataset.dbPath ?? "",
    usingDb: root.dataset.usingDb !== "false"
};

const view = document.getElementById("view");
const head = document.getElementById("page-head");
const pills = document.getElementById("status-pills");
const picker = document.getElementById("project-picker");

let state = null;
let selected = picker?.value ?? null;
let section = "project";
let creating = false;

/* ---------------------------------------------------------------- drawing helpers */

const el = (tag, attrs, ...children) => {
    const node = document.createElement(tag);

    for (const [key, value] of Object.entries(attrs || {})) {
        if (value === null || value === undefined || value === false) continue;
        if (key === "class") node.className = value;
        else if (key === "html") node.innerHTML = value;

        // A function is a handler, not an attribute. setAttribute would stringify it and the
        // browser would compile that text as the body of the handler - so "onclick: signIn"
        // became a declaration that was never called, and "() => save()" became an expression
        // that was evaluated and thrown away. Every button would have looked right and done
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

const PATHS = {
    gauge: "M12 20a8 8 0 1 1 8-8 M12 12l4.5-3.5",
    broom: "M13 3 8 8 M6 13l5-5 5 5-5 5-5-5Z M4 20h6",
    plus: "M12 5v14 M5 12h14",
    alert: "M12 4 2.5 20h19L12 4Z M12 10v4 M12 17h.01",
    check: "M4 12.5 9 17.5 20 6.5",
    trash: "M4 7h16 M9 7V5h6v2 M6 7l1 13h10l1-13"
};

const icon = name => el("span", {
    class: "icon",
    "aria-hidden": "true",
    html: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="' + (PATHS[name] ?? "") + '"/></svg>'
});

const card = (title, hint, ...children) => el("div", { class: "card" },
    title ? el("h3", {}, title) : null,
    hint ? el("p", { class: "hint" }, hint) : null,
    ...children);

const stat = (label, value, note, tone) => el("div", { class: "stat" },
    el("span", { class: "tiny muted" }, label),
    el("b", { class: tone || "" }, value),
    note ? el("span", { class: "note" }, note) : null);

const pill = (text, tone) => el("span", { class: "pill" + (tone ? " pill-" + tone : "") }, text);

const field = (label, value, attrs = {}, property) => {
    const input = el("input", Object.assign({ value: value ?? "" }, attrs));
    if (property) input.setAttribute("data-property", property);
    return el("label", { class: "field" }, el("span", {}, label), input);
};

const number = (label, value, attrs = {}, property) => field(label, value, Object.assign({ type: "number" }, attrs), property);

const checkbox = (property, checked) => {
    const box = el("input", { type: "checkbox" });
    box.checked = !!checked;
    if (property) box.setAttribute("data-property", property);
    return box;
};

const check = (label, value, property) => el("label", { class: "check" }, checkbox(property, value), el("span", {}, label));

/* ---------------------------------------------------------------- transport */

async function api(path, method = "GET", body) {
    const response = await fetch(path, {
        method,
        headers: { "Content-Type": "application/json", "X-Monitoring-Csrf": config.csrf },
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

async function run(action) {
    try {
        await action();
        await load();
        say("saved");
    } catch (error) {
        say(error.message, true);
    }
}

/* ---------------------------------------------------------------- reading forms */

const TEXT_PROPERTIES = ["url", "target", "token", "name", "pattern", "levels", "runAtHoursUtc"];

// Reads every tagged input under root exactly as the operator left it: no conversion, no rounding,
// no guess. Conversion happens in the caller, where it is known what the field means.
function readRaw(target) {
    const values = {};
    for (const input of target.querySelectorAll("input[data-property]")) {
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

/* ---------------------------------------------------------------- sign-in */

function wireSignIn() {
    const form = document.getElementById("sign-in");
    if (!form) return;

    form.onsubmit = async event => {
        event.preventDefault();

        const username = form.elements.username;
        const password = form.elements.password;

        try {
            await api("/admin/api/login", "POST", { username: username.value, password: password.value });
            location.reload();
        } catch (error) {
            say(error.message, true);
        }
    };

    form.elements.username?.focus();
}

async function signOut() {
    try { await api("/admin/api/logout", "POST", {}); } catch { /* already gone */ }
    location.reload();
}

/* ---------------------------------------------------------------- the console */

function project() { return (state?.projects || []).find(p => p.name === selected); }

function syncPicker() {
    if (!picker || !state) return;

    picker.textContent = "";

    for (const item of state.projects) {
        const option = el("option", { value: item.name, selected: item.name === selected ? "true" : null },
            item.database ? item.name + " · " + item.database : item.name);
        picker.append(option);
    }
}

function markNavigation() {
    for (const item of document.querySelectorAll(".nav-item[data-section]")) {
        item.setAttribute("aria-current", item.dataset.section === section ? "true" : "false");
    }
}

function drawHead() {
    if (!head) return;

    const item = document.querySelector('.nav-item[data-section="' + section + '"]');
    const title = creating ? "New project" : (item?.dataset.title ?? "Monitoring");
    const subtitle = creating
        ? "A project is one monitored application with its own database, its own probes and its own retention rules."
        : (item?.dataset.sub ?? "");

    head.textContent = "";
    head.append(el("h1", {}, title), el("p", { class: "sub" }, subtitle));
}

function drawPills() {
    if (!pills || !state) return;

    const projects = state.projects.length;
    pills.textContent = "";
    pills.append(
        pill(projects + (projects === 1 ? " project" : " projects"), "accent"),
        pill((state.runningProbes ?? 0) + " probes running"));
}

async function load() {
    state = await api("/admin/api/state");
    if (!selected || !state.projects.some(p => p.name === selected)) selected = state.projects[0]?.name ?? null;
    render();
}

function render() {
    if (!state || !view) return;

    markNavigation();
    drawHead();
    drawPills();
    syncPicker();

    view.textContent = "";

    if (creating) { renderNewProject(); return; }
    if (section === "activity") { renderActivity(); return; }
    if (section === "host") { renderHost(); return; }

    if (!selected) {
        view.append(card(null, null,
            el("p", { class: "empty" }, "No project is configured yet."),
            el("div", { class: "actions", style: "justify-content:center" },
                el("button", { class: "btn btn-primary", onclick: () => { creating = true; render(); } }, icon("plus"), "New project"))));
        return;
    }

    const current = project();
    if (section === "project") renderProject(current);
    if (section === "probes") renderProbes(current);
    if (section === "retention") renderRetention(current);
    if (section === "capacity") renderCapacity(current);
    if (section === "storage") renderStorage(current);
    if (section === "compaction") renderCompaction(current);
}

function wireNavigation() {
    for (const item of document.querySelectorAll(".nav-item[data-section]")) {
        item.onclick = () => {
            section = item.dataset.section;
            if (section !== "project") creating = false;
            render();
        };
    }

    document.getElementById("new-project")?.addEventListener("click", () => {
        creating = true;
        section = "project";
        render();
    });

    document.getElementById("sign-out")?.addEventListener("click", signOut);

    picker?.addEventListener("change", event => {
        selected = event.target.value;
        creating = false;
        render();
    });
}

/* ---------------------------------------------------------------- sections */

function renderNewProject() {
    const name = el("input", { value: "", placeholder: "my-project" });
    const connection = el("input", { placeholder: "Server=localhost,1433;Database=Monitoring;User Id=...;Password=...;TrustServerCertificate=True" });
    const enabled = checkbox("enabled", true);
    const sortOrder = el("input", { type: "number", value: 0 });

    view.append(card("New project",
        "The monitor never connects to an application's own database - this connection string is the monitor's own store for its metric and health rows.",
        el("div", { class: "banner" }, icon("alert"),
            el("div", {}, el("b", {}, "Create the database first."),
                el("div", { class: "tiny muted" }, "The monitor creates the tables inside it, never the database itself, so a connection string naming a database that does not exist will fail every write."))),
        el("div", { class: "grid" },
            el("label", { class: "field" }, el("span", {}, "Name"), name),
            number("Sort order", 0, {}, "sortOrder"),
            el("label", { class: "field span-2" }, el("span", {}, "Connection string"), connection),
            el("label", { class: "check span-2" }, enabled, el("span", {}, "Watch this project as soon as it is saved"))),
        el("div", { class: "actions" },
            el("button", { class: "btn btn-primary", onclick: () => createProject(name, connection, enabled, sortOrder) }, icon("plus"), "Create project"),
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

function renderProject(p) {
    const name = el("input", { value: p.name, readonly: "readonly" });
    const database = el("input", { value: p.database, readonly: "readonly" });
    const connection = el("input", { placeholder: "leave blank to keep the current one" });
    const enabled = checkbox("enabled", p.enabled);
    const sortOrder = el("input", { type: "number", value: p.sortOrder ?? 0 });
    const capacity = p.storageState?.capacity;

    view.append(card(null, null,
        el("div", { class: "grid" },
            stat("Fill", capacity ? (capacity.usedPercentOfMax ?? 0).toFixed(1) + "%" : "—", capacity?.level || "not measured yet"),
            stat("Database", (capacity?.usedMb ?? 0).toFixed(0) + " MB", "of " + ((capacity?.maxMb ?? 0).toFixed(0)) + " MB"),
            stat("Health targets", String((p.healthTargets || []).length), (p.healthTargets || []).filter(t => t.enabled !== false).length + " enabled"),
            stat("Refused writes", String(p.storageState?.writeFaults ?? 0), p.storageState?.metricWritesPaused ? "metric writes paused" : "writing normally"))));

    view.append(card("Project", "The name is how every row this project writes is attributed. The database is read from the connection string.",
        el("div", { class: "grid" },
            el("label", { class: "field" }, el("span", {}, "Name"), name),
            el("label", { class: "field" }, el("span", {}, "Database"), database),
            el("label", { class: "field span-2" }, el("span", {}, "Connection string"), connection),
            number("Sort order", p.sortOrder ?? 0, {}, "sortOrder"),
            el("label", { class: "check span-2" }, enabled, el("span", {}, "Watch this project"))),
        el("div", { class: "actions" },
            el("button", {
                class: "btn btn-primary",
                onclick: () => save({
                    name: p.name,
                    enabled: enabled.checked,
                    sortOrder: Number(sortOrder.value) || 0,
                    connectionString: connection.value.trim() || null
                })
            }, icon("check"), "Save"))));

    view.append(card("Danger zone", "Deleting a project removes its configuration. The database it wrote to is never touched.",
        el("div", { class: "actions", style: "margin-top:0" },
            el("button", { class: "btn btn-danger", onclick: () => removeProject(p.name) }, icon("trash"), "Delete this project"))));
}

function renderProbes(p) {
    view.append(card("Metrics scrape",
        "One scrape per interval. The URL must answer with Prometheus text; a protected endpoint needs the token.",
        probeFields(p.metricProbe, "metric")));

    const targets = p.healthTargets || [];

    view.append(card("Health targets",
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

    view.append(card("Add a health target",
        "Vary the initial delay between targets so they do not all ask their site for a health report at the same moment.",
        probeFields({ enabled: true, url: "", target: "", intervalSeconds: 60, initialDelaySeconds: 0 }, "target", p.name)));
}

function probeFields(probe, kind, projectName) {
    const form = el("div", { class: "grid" });
    const url = "/admin/api/projects/" + encodeURIComponent(projectName ?? selected)
        + (kind === "target" ? "/targets" : "");

    const tagged = (label, input, property) => {
        input.setAttribute("data-property", property);
        form.append(el("label", { class: "field" }, el("span", {}, label), input));
    };

    if (kind === "target") {
        tagged("Name stored with every row", el("input", { value: probe.target || "", placeholder: "api" }), "target");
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
        el("button", { class: "btn btn-primary", onclick: () => saveProbe(projectName ?? selected, url, kind, form) }, icon("check"), "Save")));

    return form;
}

async function saveProbe(projectName, url, kind, form) {
    const body = readTagged(form);

    if (kind === "metric") {
        const metric = {
            enabled: body.enabled,
            url: body.url,
            intervalSeconds: body.intervalSeconds,
            initialDelaySeconds: body.initialDelaySeconds
        };
        if (body.token && body.token !== MASK) metric.token = body.token;
        await run(() => api("/admin/api/projects", "POST", { name: projectName, metricProbe: metric }));
        return;
    }

    await run(() => api(url, "POST", body));
}

function renderRetention(p) {
    const rules = p.retention?.rules || [];

    view.append(card("Rules",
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

    view.append(card("Add a rule", "A pattern is matched against the metric name; the first match wins.",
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

const OPTION_TITLES = {
    storage: ["Writing", "Batching decides how much pressure a scrape puts on the database. Lower the rows per transaction if a write is refused for lack of room."],
    compaction: ["Compaction", "Folding raw rows into the summaries the dashboard reads. Left alone, this is what keeps a year of history readable in a few megabytes."]
};

function renderStorage(p) {
    // The names below are the ones the API puts in its JSON, which are camelCase because that is
    // what the serializer writes. A PascalCase name here reads undefined, the field is drawn
    // empty, and saving it writes an empty value over a setting that was working.
    renderOptions(p, "storage", [
        ["spanMinutes", "Span (minutes)"], ["maxSpanMinutes", "Maximum span (minutes)"],
        ["maxRowsPerTransaction", "Maximum rows per transaction"], ["maxSpansPerPass", "Maximum spans per pass"],
        ["spanPauseMilliseconds", "Pause between spans (ms)"], ["emergencyBatchRows", "Emergency batch rows"],
        ["commandTimeoutSeconds", "Command timeout (seconds)"], ["runLogRetentionDays", "Run log retention (days)"]
    ], [["deduplicatePayloads", "Deduplicate health payloads"]]);
}

function renderCompaction(p) {
    renderOptions(p, "compaction", [
        ["pollMinutes", "Poll (minutes)"], ["minIntervalMinutes", "Minimum interval (minutes)"],
        ["shrinkMinimumDeletedRows", "Shrink after this many deleted rows"], ["passTimeoutSeconds", "Pass timeout (seconds)"]
    ], [["enabled", "Enabled"], ["triggerOnCapacity", "Trigger on capacity"], ["shrinkAfterCompaction", "Shrink the file after a pass"]],
        "runAtHoursUtc");
}

function renderOptions(p, key, numbers, flags, arrayKey) {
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
    view.append(card(title, hint, form));
}

function renderCapacity(p) {
    const s = p.storageState;
    const capacity = p.capacity || {};
    const percent = s?.capacity ? (s.capacity.usedPercentOfMax ?? 0) : null;
    const level = s?.capacity?.level || "unknown";

    const tone = level === "emergency" || level === "health-only" ? "bad"
        : level === "trim" ? "warn"
            : level === "compact-early" ? "accent"
                : level === "normal" ? "ok" : "";

    view.append(card("Database right now",
        "Measured from the database itself on every poll. Nothing here is a configured size: the budget is whatever the file is allowed to grow to.",
        el("div", { class: "grid" },
            el("div", { class: "span-2" },
                el("div", { style: "display:flex;align-items:baseline;gap:10px;flex-wrap:wrap" },
                    el("b", { style: "font-size:34px;font-variant-numeric:tabular-nums;letter-spacing:-.02em" }, percent === null ? "—" : percent.toFixed(1) + "%"),
                    pill(level, tone),
                    el("span", { class: "tiny muted" }, (s?.capacity?.usedMb ?? 0).toFixed(0) + " MB of " + ((s?.capacity?.maxMb ?? 0).toFixed(0)) + " MB")),
                el("div", { class: "meter" }, el("i", { style: "width:" + Math.min(100, percent || 0) + "%;background:var(--" + (tone || "accent") + ")" })),
                el("div", { class: "meter-scale" },
                    el("span", {}, "0%"),
                    el("span", {}, "trim " + (capacity.trimPercent ?? 85) + "%"),
                    el("span", {}, "health-only " + (capacity.healthOnlyPercent ?? 93) + "%"),
                    el("span", {}, "100%"))),
            stat("Refused writes", String(s?.writeFaults ?? 0), s?.metricWritesPaused ? "metric writes paused" : "writing normally"),
            stat("Last pass", s?.lastCompaction ? s.lastCompaction.status : "—", s?.lastCompaction?.trigger || "no pass yet")),
        el("div", { class: "actions" },
            el("button", { class: "btn btn-primary", onclick: () => compact(p.name) }, icon("broom"), "Compact now"))));

    const ladder = el("div", { class: "grid" });

    for (const [property, label] of [
        ["budgetTargetPercent", "Budget target %"], ["compactEarlyPercent", "Compact early %"],
        ["trimPercent", "Trim %"], ["healthOnlyPercent", "Health only %"], ["emergencyPercent", "Emergency %"],
        ["pollMinutes", "Poll (minutes)"], ["maxDatabaseSizeMb", "Maximum database size (MB)"],
        ["emergencyMaxBatchesPerCycle", "Emergency batches per cycle"]
    ]) {
        ladder.append(number(label, capacity[property] ?? "", {}, property));
    }

    const enabled = checkbox("enabled", capacity.enabled !== false);
    ladder.append(el("label", { class: "check" }, enabled, el("span", {}, "The ladder is running")));
    ladder.append(el("div", { class: "actions span-2" },
        el("button", { class: "btn btn-primary", onclick: () => saveSection(p, "capacity", ladder) }, icon("check"), "Save")));

    view.append(card("The ladder",
        "Five rungs. As the database fills, the monitor stops doing expensive things first and deletes oldest-first last. A number left blank falls back to whatever the file allows.",
        ladder));
}

function renderHost() {
    const host = state.host || {};
    const self = host.selfHealth || {};

    view.append(card("Self health",
        "This host asks its own /health on an interval. It proves the monitor is actually listening, which a state object alone cannot.",
        el("div", { class: "grid" },
            field("Url", self.url || "", {}, "url"),
            number("Interval (seconds)", self.intervalSeconds ?? 60, {}, "intervalSeconds"),
            number("Initial delay (seconds)", self.initialDelaySeconds ?? 10, {}, "initialDelaySeconds"),
            el("label", { class: "check" }, checkbox("selfEnabled", self.enabled !== false), el("span", {}, "Enabled")))));

    view.append(card("Host", "How hard the monitor tries before it gives up on a target, and how fast it notices a loop that has stopped.",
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

    view.append(card("Password",
        "The generated one was printed once at start-up. Changing it here does not restart anything.",
        el("div", { class: "grid" },
            field("Current password", "", { type: "password", autocomplete: "current-password" }, "currentPassword"),
            field("New password (at least 8 characters)", "", { type: "password", autocomplete: "new-password" }, "newPassword")),
        el("div", { class: "actions" },
            el("button", { class: "btn btn-primary", onclick: () => changePassword() }, icon("check"), "Change password"))));
}

function renderActivity() {
    const entries = state.audit || [];

    view.append(card("Audit log",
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

/* ---------------------------------------------------------------- writing */

function save(patch) {
    run(() => api("/admin/api/projects", "POST", Object.assign({ name: selected }, patch)));
}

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
    const values = readRaw(document);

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
    const values = readRaw(document);

    await run(() => api("/admin/api/password", "POST", {
        currentPassword: values.currentPassword ?? "",
        newPassword: values.newPassword ?? ""
    }));
}

/* ---------------------------------------------------------------- start */

if (config.signedIn) {
    wireNavigation();
    load().catch(error => {
        if (view) view.append(el("div", { class: "banner banner-bad" }, icon("alert"), el("div", {}, error.message)));
    });
} else {
    wireSignIn();
}