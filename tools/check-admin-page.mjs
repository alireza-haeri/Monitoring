// Renders the admin panel the way a browser does and asserts that it is actually usable.
//
// The panel is built entirely by JavaScript into an empty <div id="app">, so a single syntax
// error anywhere in the script leaves a blank white page - no error, no hint, and every test in
// the .NET suite still passing. That is what happened: the page parsed as C#, compiled, served,
// and rendered nothing at all.
//
// It also checks that the buttons do something. Attaching a handler with setAttribute stringifies
// the function, and the browser compiles that text as the body of the handler - so a declaration
// is made and never called. The page looks complete and no button on it works.
//
// Run from the repository root:  node tools/check-admin-page.mjs

import { readFileSync } from "node:fs";
import { JSDOM, VirtualConsole } from "jsdom";

const problems = [];

const source = readFileSync("Web.Monitoring/Admin/AdminPage.cs", "utf8");
const start = source.indexOf("<script>");
const end = source.indexOf("</script>");

if (start < 0 || end < 0) {
    console.error("::error title=admin page::AdminPage.cs has no <script> block");
    process.exit(1);
}

// The same substitutions the server makes, with values from a run that is signed out and watching
// a database, which is the state the panel is opened in.
const script = source
    .slice(start + "<script>".length, end)
    .split("</html>")[0]
    .replaceAll("__CSRF__", "")
    .replaceAll("__SIGNED_IN__", "false")
    .replaceAll("__ENABLED__", "true")
    .replaceAll("__USERNAME__", "")
    .replaceAll("__DBPATH__", "/srv/app/App_Data/monitoring-config.db")
    .replaceAll("__USINGDB__", "true");

const leftovers = script.match(/__[A-Z]+__/g);
if (leftovers) {
    problems.push(`the page still contains unreplaced placeholders: ${[...new Set(leftovers)].join(", ")}`);
}

// A script that throws reports through the virtual console rather than through a failed
// assertion, and without it the stack trace buries the one line that matters.
const console_ = new VirtualConsole();
console_.on("jsdomError", error => {
    // The page reloads after signing in, and jsdom does not implement navigation. That is the
    // browser's job to prove; here it is noise that hides real errors.
    if (!/Not implemented: navigation/.test(error.message)) {
        problems.push(`the page threw while running: ${error.message}`);
    }
});

const dom = new JSDOM(
    `<!doctype html><html><body><div id="app"></div><script>${script}</script></body></html>`,
    { runScripts: "dangerously", url: "http://localhost:5214/admin", virtualConsole: console_ }
);

const { window } = dom;
const document = window.document;

// What the page fetched, so a click can be shown to have done something rather than merely
// looked like it did.
const calls = [];
window.fetch = (url, options) => {
    calls.push({ url: String(url), method: options?.method ?? "GET" });
    return Promise.resolve({
        ok: true,
        status: 200,
        json: () => Promise.resolve({ projects: [], host: {}, audit: [] }),
    });
};

const app = document.getElementById("app");

if (!app) {
    problems.push("the page has no #app element for the panel to render into");
} else if (app.children.length === 0) {
    problems.push(
        "the page rendered nothing: #app is empty. The script did not run - almost always a " +
        "syntax error, and a browser reports it only in the console."
    );
}

const username = document.querySelector('input[autocomplete="username"]');
const password = document.querySelector('input[autocomplete="current-password"]');

if (!username) problems.push("there is no username field, so nobody can sign in");
if (!password) problems.push("there is no password field, so nobody can sign in");

const signIn = [...document.querySelectorAll("button")].find(b => /sign in/i.test(b.textContent));

if (!signIn) {
    problems.push("there is no Sign in button");
} else if (typeof signIn.onclick !== "function") {
    problems.push("the Sign in button has no handler attached");
} else {
    username.value = "admin";
    password.value = "a-password";

    signIn.onclick(new window.MouseEvent("click", { bubbles: true }));

    // The handler is asynchronous, so let the microtask queue drain before looking.
    setTimeout(() => {
        if (!calls.some(call => call.url.includes("/admin/api/login"))) {
            problems.push(
                "clicking Sign in did not call the login endpoint. The handler is attached as an " +
                "attribute rather than a property, so the browser treats it as a declaration and " +
                "never runs it."
            );
        }

        report();
    }, 0);
}

function report() {
    if (problems.length > 0) {
        for (const problem of problems) console.error(`::error title=admin page::${problem}`);
        console.error(`\n${problems.length} problem(s) with the admin page`);
        process.exit(1);
    }

    console.log("the admin page renders and its Sign in button reaches the login endpoint");
}

// If there was no Sign in button the callback above never runs, so report here instead.
if (!signIn) report();