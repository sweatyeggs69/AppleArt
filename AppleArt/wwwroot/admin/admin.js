const $ = (selector, root = document) => root.querySelector(selector);
const $$ = (selector, root = document) => [...root.querySelectorAll(selector)];

const esc = value => String(value ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const number = value => Number(value ?? 0).toLocaleString();
const when = value => {
    const date = new Date(value);
    const seconds = Math.round((Date.now() - date) / 1000);
    if (seconds < 60) return "just now";
    if (seconds < 3600) return `${Math.floor(seconds / 60)} min ago`;
    if (seconds < 86400) return `${Math.floor(seconds / 3600)} h ago`;
    return date.toLocaleDateString(undefined, { month: "short", day: "numeric", year: "numeric" });
};
const decode = value => {
    try { return decodeURIComponent(value.replace(/\+/g, " ")); } catch { return value; }
};
const debounce = (fn, ms = 250) => {
    let timer;
    return (...args) => { clearTimeout(timer); timer = setTimeout(() => fn(...args), ms); };
};

async function api(path, { method = "GET", body } = {}) {
    const response = await fetch(`/admin/api${path}`, {
        method,
        credentials: "same-origin",
        headers: { "X-AppleArt-Admin": "1", ...(body ? { "Content-Type": "application/json" } : {}) },
        body: body ? JSON.stringify(body) : undefined
    });
    if (response.status === 401 && path !== "/login") {
        showLogin();
        throw new Error("Signed out");
    }
    if (!response.ok) {
        let message = `${response.status} ${response.statusText}`;
        try {
            const text = await response.text();
            if (text) {
                try {
                    const parsed = JSON.parse(text);
                    message = typeof parsed === "string" ? parsed : parsed.detail ?? parsed.title ?? text;
                } catch { message = text; }
            }
        } catch { }
        throw new Error(message);
    }
    return response.status === 204 ? null : response.json();
}

function toast(message) {
    const element = $("#toast");
    element.textContent = message;
    element.style.opacity = "1";
    clearTimeout(toast.timer);
    toast.timer = setTimeout(() => { element.style.opacity = "0"; }, 2200);
}

function emptyRow(text) {
    return `<li class="px-5 py-10 text-center text-sm text-zinc-500">${esc(text)}</li>`;
}

// MARK: Session

function showLogin() {
    $("#app").classList.add("hidden");
    $("#login").classList.remove("hidden");
    $("#password").focus();
}

function showApp() {
    $("#login").classList.add("hidden");
    $("#app").classList.remove("hidden");
    selectTab(location.hash.slice(1) || "overview");
}

$("#loginForm").addEventListener("submit", async event => {
    event.preventDefault();
    const error = $("#loginError");
    error.classList.add("hidden");
    try {
        await api("/login", { method: "POST", body: { password: $("#password").value } });
        $("#password").value = "";
        showApp();
    } catch (e) {
        error.textContent = e.message.startsWith("401") ? "Wrong password." : e.message.startsWith("429") ? "Too many tries. Wait a minute." : e.message;
        error.classList.remove("hidden");
    }
});

$("#logout").addEventListener("click", async () => {
    await api("/logout", { method: "POST" }).catch(() => { });
    showLogin();
});

// MARK: Tabs

const loaders = {
    overview: loadOverview,
    nomatches: loadNoMatches,
    overrides: loadOverrides,
    cache: () => loadCache(true)
};

function selectTab(tab) {
    if (!loaders[tab]) tab = "overview";
    history.replaceState(null, "", `#${tab}`);
    $$("#tabs .tab").forEach(button => button.classList.toggle("active", button.dataset.tab === tab));
    $$("[data-panel]").forEach(panel => panel.classList.toggle("hidden", panel.dataset.panel !== tab));
    loaders[tab]().catch(e => toast(e.message));
}

$$("#tabs .tab").forEach(button => button.addEventListener("click", () => selectTab(button.dataset.tab)));

function segmented(container, attribute, onChange) {
    const buttons = $$(".seg", container);
    const select = value => {
        buttons.forEach(button => button.classList.toggle("active", button.dataset[attribute] === value));
        onChange(value);
    };
    buttons.forEach(button => button.addEventListener("click", () => select(button.dataset[attribute])));
    buttons.forEach(button => button.classList.toggle("active", button === buttons[0]));
    return buttons[0].dataset[attribute];
}

// MARK: Overview

async function loadOverview() {
    const data = await api("/overview");
    const m = data.metrics;
    const hits = (m.cache.hit ?? 0) + (m.cache.stale ?? 0);
    const cacheTotal = hits + (m.cache.miss ?? 0);
    const appleErrors = Object.entries(m.apple).filter(([code]) => Number(code) >= 400).reduce((sum, [, count]) => sum + count, 0) + m.appleFailures;
    const appleTotal = Object.values(m.apple).reduce((sum, count) => sum + count, 0);
    const throttled = m.statuses["429"] ?? 0;

    const pill = $("#statusPill");
    pill.textContent = data.rateLimited ? "Apple Rate Limited" : "Operational";
    pill.className = `rounded-full px-2.5 py-1 text-xs font-medium ${data.rateLimited
        ? "bg-amber-100 text-amber-800 dark:bg-amber-500/15 dark:text-amber-300"
        : "bg-emerald-100 text-emerald-800 dark:bg-emerald-500/15 dark:text-emerald-300"}`;

    const card = (label, value, detail) => `
        <div class="card">
            <div class="text-xs font-medium text-zinc-500">${esc(label)}</div>
            <div class="mt-1 text-2xl font-semibold tabular-nums">${esc(value)}</div>
            <div class="mt-1 text-xs text-zinc-500">${esc(detail)}</div>
        </div>`;
    $("#statCards").innerHTML = [
        card("Requests", number(m.totalRequests), `since ${new Date(m.startedAt).toLocaleString()}`),
        card("Cache Hit Rate", cacheTotal ? `${Math.round(hits / cacheTotal * 100)}%` : "–", `${number(hits)} of ${number(cacheTotal)} lookups`),
        card("Apple Calls", number(appleTotal), `${number(appleErrors)} failed · ${number(m.apple["429"] ?? 0)} rate limited`),
        card("Slowed Down", number(throttled), `avg ${Math.round(m.averageMs)} ms per request`)
    ].join("");

    const db = data.database;
    const rows = [
        ["Albums", db.albums], ["Animated", db.animated], ["Artists & covers", db.staticFound],
        ["Details & credits", db.appleFound], ["No matches", db.staticNoMatch + db.appleNoMatch + db.resolutionNoMatch],
        ["Overrides", db.overrides], ["File size", `${(db.sizeBytes / 1048576).toFixed(1)} MB`]
    ];
    $("#dbStats").innerHTML = rows.map(([label, value]) => `
        <div class="flex justify-between py-2"><dt class="text-zinc-500">${esc(label)}</dt><dd class="font-medium tabular-nums">${esc(typeof value === "number" ? number(value) : value)}</dd></div>`).join("");

    const routes = Object.entries(m.routes);
    const max = Math.max(1, ...routes.map(([, count]) => count));
    $("#routeStats").innerHTML = routes.length ? routes.map(([route, count]) => `
        <div class="py-1.5">
            <div class="flex justify-between gap-4"><span class="truncate font-mono text-xs">${esc(route)}</span><span class="tabular-nums text-zinc-500">${number(count)}</span></div>
            <div class="mt-1 h-1.5 rounded-full bg-zinc-100 dark:bg-zinc-800"><div class="h-1.5 rounded-full bg-zinc-900 dark:bg-zinc-200" style="width:${count / max * 100}%"></div></div>
        </div>`).join("") : `<p class="py-6 text-center text-zinc-500">No requests yet.</p>`;

    const statusColor = status => status >= 500 ? "text-red-600 dark:text-red-400" : status === 429 ? "text-amber-600 dark:text-amber-400" : status >= 400 ? "text-zinc-500" : "text-emerald-600 dark:text-emerald-400";
    $("#recentRows").innerHTML = m.recent.length ? m.recent.map(r => `
        <tr>
            <td class="whitespace-nowrap py-2 pr-4 text-zinc-500">${esc(new Date(r.at).toLocaleTimeString())}</td>
            <td class="max-w-md truncate py-2 pr-4 font-mono text-xs" title="${esc(r.path + decode(r.query))}">${esc(r.path)}<span class="text-zinc-500">${esc(decode(r.query))}</span></td>
            <td class="py-2 pr-4 font-medium tabular-nums ${statusColor(r.status)}">${r.status}</td>
            <td class="py-2 pr-4 text-zinc-500">${esc(r.cache || "")}</td>
            <td class="py-2 text-right tabular-nums text-zinc-500">${Math.round(r.milliseconds)}</td>
        </tr>`).join("") : `<tr><td colspan="5" class="py-6 text-center text-zinc-500">No requests yet.</td></tr>`;
}

$("#refreshOverview").addEventListener("click", () => loadOverview().catch(e => toast(e.message)));

// MARK: No Matches

let noMatchType = segmented($("#noMatchType"), "type", type => {
    noMatchType = type;
    loadNoMatches().catch(e => toast(e.message));
});

async function deleteRefs(refs) {
    for (const ref of refs) {
        await api(`/cache/entry?table=${encodeURIComponent(ref.table)}&key=${encodeURIComponent(ref.key)}`, { method: "DELETE" }).catch(() => { });
    }
}

async function loadNoMatches() {
    const q = $("#noMatchSearch").value;
    const rows = await api(`/nomatches?type=${noMatchType}&q=${encodeURIComponent(q)}`);
    const list = $("#noMatchRows");
    if (!rows.length) {
        list.innerHTML = emptyRow("Nothing here.");
        return;
    }

    if (noMatchType === "albums") {
        list.innerHTML = rows.map((row, i) => `
            <li class="flex items-center gap-4 px-5 py-3">
                <div class="min-w-0 flex-1">
                    <div class="truncate font-medium">${esc(row.album)}</div>
                    <div class="truncate text-sm text-zinc-500">${esc(row.artist)}</div>
                </div>
                <span class="chip">${esc(row.source)}</span>
                <span class="hidden w-28 text-right text-xs text-zinc-500 sm:block">${esc(when(row.lastFetched))}</span>
                <button data-retry="${i}" class="btn-secondary">Retry</button>
            </li>`).join("");
        $$("[data-retry]", list).forEach(button => button.addEventListener("click", async () => {
            const row = rows[Number(button.dataset.retry)];
            await deleteRefs([row]);
            button.closest("li").remove();
            toast("Cleared. The next request asks Apple again.");
        }));
        return;
    }

    list.innerHTML = rows.map((row, i) => `
        <li class="flex items-center gap-4 px-5 py-3">
            <div class="min-w-0 flex-1">
                <div class="truncate font-medium">${esc(row.name)}</div>
                <div class="mt-1 flex flex-wrap gap-1">${row.sources.map(source => `<span class="chip">${esc(source)}</span>`).join("")}${row.pinned ? `<span class="chip !bg-emerald-100 !text-emerald-800 dark:!bg-emerald-500/15 dark:!text-emerald-300">Pinned</span>` : ""}</div>
            </div>
            <span class="hidden w-28 text-right text-xs text-zinc-500 sm:block">${esc(when(row.lastFetched))}</span>
            <button data-retry="${i}" class="btn-secondary">Retry</button>
            <button data-link="${i}" class="btn-primary">Link</button>
        </li>`).join("");
    $$("[data-retry]", list).forEach(button => button.addEventListener("click", async () => {
        await deleteRefs(rows[Number(button.dataset.retry)].refs);
        button.closest("li").remove();
        toast("Cleared. The next request asks Apple again.");
    }));
    $$("[data-link]", list).forEach(button => button.addEventListener("click", () => {
        openLinkDialog(rows[Number(button.dataset.link)].name, () => button.closest("li").remove());
    }));
}

$("#noMatchSearch").addEventListener("input", debounce(() => loadNoMatches().catch(e => toast(e.message))));

// MARK: Link dialog

let linkTarget = null;

function openLinkDialog(name, onLinked) {
    linkTarget = { name, onLinked };
    $("#linkFor").textContent = `Pin “${name}” to an Apple Music artist`;
    const form = $("#linkSearch");
    form.term.value = name;
    $("#linkResults").innerHTML = "";
    $("#linkDialog").showModal();
    searchApple(name);
}

async function searchApple(term) {
    const results = $("#linkResults");
    results.innerHTML = `<p class="py-8 text-center text-sm text-zinc-500">Searching Apple Music…</p>`;
    let artists;
    try {
        artists = await api(`/apple/artists?term=${encodeURIComponent(term)}`);
    } catch (e) {
        results.innerHTML = `<p class="py-8 text-center text-sm text-red-600 dark:text-red-400">${esc(e.message)}</p>`;
        return;
    }
    if (!artists.length) {
        results.innerHTML = `<p class="py-8 text-center text-sm text-zinc-500">No artists found. Try another spelling or paste an Apple Music link.</p>`;
        return;
    }
    results.innerHTML = artists.map((artist, i) => `
        <div class="flex items-center gap-4 rounded-xl border border-zinc-200 p-3 dark:border-zinc-800">
            ${artist.image
                ? `<img src="${esc(artist.image)}" alt="" class="h-16 w-16 flex-none rounded-full object-cover">`
                : `<div class="flex h-16 w-16 flex-none items-center justify-center rounded-full bg-zinc-100 text-lg font-semibold text-zinc-400 dark:bg-zinc-800">${esc(artist.name.charAt(0))}</div>`}
            <div class="min-w-0 flex-1">
                <div class="flex items-center gap-2">
                    <a href="${esc(artist.url)}" target="_blank" rel="noopener" class="truncate font-medium hover:underline">${esc(artist.name)}</a>
                    ${artist.logo ? `<span class="chip">Logo</span>` : ""}
                    ${artist.genre ? `<span class="chip">${esc(artist.genre)}</span>` : ""}
                </div>
                <div class="mt-0.5 line-clamp-2 text-sm text-zinc-500">${esc((artist.albums ?? []).join(" · ") || "No albums listed")}</div>
                <div class="mt-0.5 font-mono text-xs text-zinc-400">${esc(artist.id)}</div>
            </div>
            <button data-pin="${i}" class="btn-primary flex-none">Link</button>
        </div>`).join("");
    $$("[data-pin]", results).forEach(button => button.addEventListener("click", async () => {
        const artist = artists[Number(button.dataset.pin)];
        button.disabled = true;
        try {
            await api("/overrides", { method: "POST", body: { kind: "artist-pin", key: linkTarget.name, value: artist.id, label: artist.name } });
            $("#linkDialog").close();
            linkTarget.onLinked?.();
            toast(`Linked “${linkTarget.name}” to ${artist.name}`);
        } catch (e) {
            button.disabled = false;
            toast(e.message);
        }
    }));
}

$("#linkSearch").addEventListener("submit", event => {
    event.preventDefault();
    searchApple(event.target.term.value);
});

$$("dialog [data-close]").forEach(button => button.addEventListener("click", () => button.closest("dialog").close()));
$$("dialog").forEach(dialog => dialog.addEventListener("click", event => { if (event.target === dialog) dialog.close(); }));

// MARK: Overrides

const kindNames = { "artist-pin": "Pinned Artist", "hide-logo": "Hidden Logo", "block-artwork": "Blocked Artwork" };

async function loadOverrides() {
    const rows = await api("/overrides");
    const list = $("#overrideRows");
    if (!rows.length) {
        list.innerHTML = emptyRow("No overrides yet.");
        return;
    }
    list.innerHTML = rows.map((row, i) => {
        const appleLink = row.kind === "artist-pin" ? `https://music.apple.com/us/artist/${row.value}`
            : row.kind === "hide-logo" ? `https://music.apple.com/us/artist/${row.key}`
            : `https://music.apple.com/us/album/${row.key}`;
        const title = row.kind === "artist-pin" ? row.key : (row.label || row.key);
        const detail = row.kind === "artist-pin" ? `${row.label || "Apple artist"} · ${row.value}` : row.key;
        return `
            <li class="flex items-center gap-4 px-5 py-3">
                <span class="chip w-32 justify-center">${esc(kindNames[row.kind] ?? row.kind)}</span>
                <div class="min-w-0 flex-1">
                    <div class="truncate font-medium">${esc(title)}</div>
                    <a href="${esc(appleLink)}" target="_blank" rel="noopener" class="truncate text-sm text-zinc-500 hover:underline">${esc(detail)}</a>
                </div>
                <span class="hidden w-28 text-right text-xs text-zinc-500 sm:block">${esc(when(row.updatedAt))}</span>
                <button data-remove="${i}" class="btn-danger">Remove</button>
            </li>`;
    }).join("");
    $$("[data-remove]", list).forEach(button => button.addEventListener("click", async () => {
        const row = rows[Number(button.dataset.remove)];
        try {
            await api(`/overrides?kind=${encodeURIComponent(row.kind)}&key=${encodeURIComponent(row.key)}`, { method: "DELETE" });
            toast("Removed");
            loadOverrides();
        } catch (e) {
            toast(e.message);
        }
    }));
}

$("#pinForm").addEventListener("submit", event => {
    event.preventDefault();
    const name = event.target.name.value.trim();
    openLinkDialog(name, () => { event.target.reset(); loadOverrides(); });
});

for (const [formId, kind, message] of [["#hideLogoForm", "hide-logo", "Logo hidden"], ["#blockForm", "block-artwork", "Artwork blocked"]]) {
    $(formId).addEventListener("submit", async event => {
        event.preventDefault();
        const form = event.target;
        try {
            await api("/overrides", { method: "POST", body: { kind, key: form.key.value, label: form.label.value } });
            form.reset();
            toast(message);
            loadOverrides();
        } catch (e) {
            toast(e.message);
        }
    });
}

// MARK: Cache

const cacheStatuses = {
    static: [["", "Any status"], ["0", "Found"], ["1", "No match"]],
    apple: [["", "Any status"], ["0", "Found"], ["1", "No match"]],
    animated: [["", "Any"], ["1", "Animated"], ["0", "No animation"]],
    resolutions: [["", "Any status"], ["1", "Resolved"], ["2", "No match"]]
};
let cacheTable = segmented($("#cacheTable"), "table", table => {
    cacheTable = table;
    fillCacheStatuses();
    loadCache(true).catch(e => toast(e.message));
});
let cacheOffset = 0;
let cacheRows = [];

function fillCacheStatuses() {
    $("#cacheStatus").innerHTML = cacheStatuses[cacheTable].map(([value, label]) => `<option value="${value}">${esc(label)}</option>`).join("");
}
fillCacheStatuses();

async function loadCache(reset) {
    if (reset) {
        cacheOffset = 0;
        cacheRows = [];
    }
    const q = encodeURIComponent($("#cacheSearch").value);
    const status = $("#cacheStatus").value;
    const page = await api(`/cache?table=${cacheTable}&q=${q}&status=${status}&offset=${cacheOffset}`);
    cacheRows = cacheRows.concat(page.rows);
    cacheOffset = cacheRows.length;
    $("#cacheMore").classList.toggle("hidden", !page.hasMore);

    const list = $("#cacheRows");
    if (!cacheRows.length) {
        list.innerHTML = emptyRow("No entries.");
        return;
    }
    list.innerHTML = cacheRows.map((row, i) => `
        <li class="flex items-center gap-4 px-5 py-2.5">
            <div class="min-w-0 flex-1">
                <div class="truncate font-mono text-xs">${esc(row.key)}</div>
                ${row.summary ? `<div class="truncate text-sm text-zinc-500">${esc(row.summary)}</div>` : ""}
            </div>
            <span class="chip">${esc(row.status)}</span>
            <span class="hidden w-28 text-right text-xs text-zinc-500 sm:block">${esc(when(row.lastFetched))}</span>
            <button data-view="${i}" class="btn-secondary">View</button>
            <button data-delete="${i}" class="btn-danger">Delete</button>
        </li>`).join("");
    $$("[data-view]", list).forEach(button => button.addEventListener("click", async () => {
        const row = cacheRows[Number(button.dataset.view)];
        try {
            const entry = await api(`/cache/entry?table=${cacheTable}&key=${encodeURIComponent(row.key)}`);
            $("#entryTitle").textContent = row.key;
            $("#entryBody").textContent = JSON.stringify(entry, null, 2);
            $("#entryDialog").showModal();
        } catch (e) {
            toast(e.message);
        }
    }));
    $$("[data-delete]", list).forEach(button => button.addEventListener("click", async () => {
        const row = cacheRows[Number(button.dataset.delete)];
        try {
            await api(`/cache/entry?table=${cacheTable}&key=${encodeURIComponent(row.key)}`, { method: "DELETE" });
            button.closest("li").remove();
            toast("Deleted. The next request asks Apple again.");
        } catch (e) {
            toast(e.message);
        }
    }));
}

$("#cacheSearch").addEventListener("input", debounce(() => loadCache(true).catch(e => toast(e.message))));
$("#cacheStatus").addEventListener("change", () => loadCache(true).catch(e => toast(e.message)));
$("#cacheMore").addEventListener("click", () => loadCache(false).catch(e => toast(e.message)));

$("#refreshArtistForm").addEventListener("submit", async event => {
    event.preventDefault();
    const form = event.target;
    try {
        const result = await api("/artist/refresh", { method: "POST", body: { name: form.name.value } });
        toast(result.removed ? "Artist cleared. The next request asks Apple again." : "Nothing cached for that artist.");
        form.reset();
    } catch (e) {
        toast(e.message);
    }
});

// MARK: Start

api("/session").then(session => session.signedIn ? showApp() : showLogin()).catch(() => showLogin());
