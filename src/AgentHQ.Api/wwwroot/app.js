// Agent HQ web UI — plain ES modules, no build step, no external requests.
// Reads the same REST surface OpenClaw uses and follows GET /events with Last-Event-ID
// replay, falling back to ?sinceSeq= polling while the stream is down.

// Lifecycle order; also the secondary sort under a status sort and the "all" reading order.
const STATUS_ORDER = [
  "submitted", "refining", "in_review", "implementing", "implemented",
  "verifying", "verified", "done", "deferred", "abandoned",
];
const STATUS_LABEL = {
  submitted: "Submitted", refining: "Refining", in_review: "In review", implementing: "Implementing",
  implemented: "Implemented", verifying: "Verifying", verified: "Verified", done: "Done",
  deferred: "Deferred", abandoned: "Abandoned", fixing: "Fixing",
};
// Lifecycle order matching Core PlanStatusCodes.AllCodes; every status the API can return.
const FILTER_STATUS_ORDER = [
  "submitted", "refining", "in_review", "implementing", "implemented",
  "verifying", "verified", "done", "deferred", "abandoned", "fixing",
];
const STATUS_FILTER_KEY = "agenthq.statusFilter";
// STATUS_FILTER_HELPERS_BEGIN
const ACTIVE_EXCLUDED_STATUSES = new Set(["done", "abandoned", "deferred", "cancelled"]);
// Active = every status except done/abandoned/deferred/cancelled (case-insensitive).
function activeStatusSelection(statuses) {
  return [...new Set((statuses || []).map((v) => String(v)).filter((v) => v && !ACTIVE_EXCLUDED_STATUSES.has(v.toLowerCase())))];
}
// Empty selection behaves as All. Matching is case-insensitive.
function statusFilterMatches(status, selected) {
  if (!Array.isArray(selected) || selected.length === 0) return true;
  const s = String(status || "").toLowerCase();
  return selected.some((v) => String(v).toLowerCase() === s);
}
function parseStatusFilter(raw) {
  if (!raw) return [];
  try {
    const parsed = JSON.parse(raw);
    if (Array.isArray(parsed)) return [...new Set(parsed.filter((v) => typeof v === "string" && v))];
  } catch { /* corrupt localStorage value: fall back to All */ }
  return [];
}
function serializeStatusFilter(selected) {
  return JSON.stringify([...new Set((Array.isArray(selected) ? selected : []).filter((v) => typeof v === "string" && v))]);
}
// STATUS_FILTER_HELPERS_END
// Action repertoire with the states each action is legal from (mirrors PlanStateMachine;
// the server is still the authority and its refusals are shown verbatim).
const ACTIONS = [
  { id: "sendback", label: "Send back to refining", to: "refining", from: ["in_review"], needsNote: true },
  { id: "implemented", label: "Mark implemented", to: "implemented", from: ["implementing", "fixing"] },
  { id: "verify", label: "Enter verification", to: "verifying", from: ["implemented"] },
  { id: "pass", label: "Pass verification", to: "verified", from: ["verifying"] },
  { id: "fail", label: "Fail → fixing", to: "fixing", from: ["verifying"], needsNote: true },
  { id: "done", label: "Close out (done)", to: "done", from: ["verified"] },
  { id: "defer", label: "Defer", to: "deferred", from: ["submitted", "refining", "in_review", "implementing", "implemented", "verifying", "fixing", "done", "verified"], needsNote: true },
  { id: "reactivate", label: "Reactivate", to: "refining", from: ["deferred"] },
  { id: "abandon", label: "Abandon", to: "abandoned", from: ["submitted", "refining", "in_review", "implementing", "implemented", "verifying", "fixing", "deferred", "done", "verified"], needsNote: true },
];

const state = {
  plans: new Map(),
  spokePlans: new Map(),
  workers: [],
  repos: [],
  sessions: new Map(),
  health: null,
  lastSeq: 0,
  filter: "all",
  statusFilter: [],
  repoFilter: "",
  search: "",
  sort: "updated",
  dir: "desc",
  selected: null,
  unread: 0,
  stream: null,
  pollTimer: null,
  conn: "idle",
  tab: "content",
  workers: [],
  pairingNonce: null,
  view: "table",
  dashboard: null,
  boardRefreshTimer: null,
  showBuildActivity: false,
  problemShowAll: false,
};

const $ = (sel) => document.querySelector(sel);
const el = (tag, cls, text) => {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  if (text !== undefined) node.textContent = text;
  return node;
};

// ---------- api ----------

async function api(path, options = {}) {
  const res = await fetch(path, {
    headers: { "Content-Type": "application/json", ...(options.headers || {}) },
    ...options,
  });
  const text = await res.text();
  let body = null;
  if (text) {
    try { body = JSON.parse(text); } catch { body = text; }
  }
  if (!res.ok) {
    const err = new Error((body && body.error) || `${res.status} ${res.statusText}`);
    err.status = res.status;
    err.body = body;
    throw err;
  }
  return body;
}

// ---------- formatting ----------

const ago = (iso) => {
  const then = new Date(iso).getTime();
  if (Number.isNaN(then)) return "";
  const s = Math.max(0, Math.round((Date.now() - then) / 1000));
  if (s < 60) return `${s}s ago`;
  if (s < 3600) return `${Math.round(s / 60)}m ago`;
  if (s < 86400) return `${Math.round(s / 3600)}h ago`;
  return `${Math.round(s / 86400)}d ago`;
};

const clock = (iso) => new Date(iso).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" });

function toast(message, kind = "") {
  const t = $("#toast");
  t.textContent = message;
  t.className = `toast ${kind}`;
  clearTimeout(toast._timer);
  toast._timer = setTimeout(() => t.classList.add("hidden"), kind === "error" ? 8000 : 3500);
}

// Minimal, safe markdown: escapes everything, supports headings, lists, checkboxes,
// fenced code, inline code, bold, links (same-site or https), and paragraphs.
function renderMarkdown(md) {
  const esc = (s) => s.replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  const inline = (s) => esc(s)
    .replace(/`([^`]+)`/g, "<code>$1</code>")
    .replace(/\*\*([^*]+)\*\*/g, "<strong>$1</strong>")
    .replace(/\[([^\]]+)\]\((https?:\/\/[^)\s]+|\/[^)\s]*)\)/g, '<a href="$2" rel="noopener">$1</a>');

  const out = [];
  let inCode = false, list = null, inTable = false;
  const closeList = () => { if (list) { out.push(`</${list}>`); list = null; } };
  const closeTable = () => { if (inTable) { out.push("</tbody></table>"); inTable = false; } };

  for (const raw of md.replace(/\r\n/g, "\n").split("\n")) {
    if (raw.trim().startsWith("```")) {
      closeList(); closeTable();
      out.push(inCode ? "</code></pre>" : "<pre><code>");
      inCode = !inCode;
      continue;
    }
    if (inCode) { out.push(esc(raw)); continue; }

    // The drawer already shows the plan name as its title, so the document's own h1 renders
    // as h2 and everything else keeps its relative level (## Goal → h2, ### L-1 → h3).
    const h = /^(#{1,4})\s+(.*)$/.exec(raw);
    if (h) { closeList(); closeTable(); const lvl = Math.min(h[1].length, 4); out.push(`<h${lvl}>${inline(h[2])}</h${lvl}>`); continue; }

    const task = /^(\s*)[-*]\s+\[([ xX])\]\s+(.*)$/.exec(raw);
    if (task) {
      if (list !== "ul") { closeList(); list = "ul"; out.push("<ul>"); }
      out.push(`<li class="task"><input type="checkbox" disabled ${task[2] !== " " ? "checked" : ""}> ${inline(task[3])}</li>`);
      continue;
    }
    const li = /^(\s*)[-*]\s+(.*)$/.exec(raw);
    if (li) {
      if (list !== "ul") { closeList(); list = "ul"; out.push("<ul>"); }
      out.push(`<li>${inline(li[2])}</li>`);
      continue;
    }
    if (/^\s*$/.test(raw)) { closeList(); closeTable(); continue; }

    if (raw.startsWith("|")) {
      closeList();
      const cells = raw.split("|").slice(1, -1).map((c) => c.trim());
      if (cells.every((c) => /^:?-{2,}:?$/.test(c))) continue;
      if (!inTable) { out.push("<table><tbody>"); inTable = true; }
      out.push(`<tr>${cells.map((c) => `<td>${inline(c)}</td>`).join("")}</tr>`);
      continue;
    }
    closeTable();
    out.push(`<p>${inline(raw)}</p>`);
  }
  if (inCode) out.push("</code></pre>");
  closeList(); closeTable();
  return out.join("\n");
}

// ---------- data loading ----------

// Build panel: collapsed by default so the plan board is the first thing on load; the
// operator's choice persists in localStorage. The collapsed header still carries the
// summary (state · current step · open problems · snapshot age) so collapse is not blindness.
const BUILD_PANEL_KEY = "agenthq.buildPanel.collapsed";

function setBuildCollapsed(collapsed, persist = true) {
  const panel = $("#build-panel");
  if (!panel) return;
  panel.classList.toggle("collapsed", collapsed);
  const btn = $("#btn-build");
  if (btn) btn.setAttribute("aria-expanded", collapsed ? "false" : "true");
  if (persist) {
    try { localStorage.setItem(BUILD_PANEL_KEY, collapsed ? "1" : "0"); } catch { /* storage blocked (private mode): collapse still works for this page */ }
  }
}

function restoreBuildPanel() {
  let collapsed = true;
  try {
    const saved = localStorage.getItem(BUILD_PANEL_KEY);
    if (saved === "0") collapsed = false;
    else if (saved === "1") collapsed = true;
  } catch { /* storage blocked: default collapsed */ }
  setBuildCollapsed(collapsed, false);
}

function restoreStatusFilter() {
  try {
    state.statusFilter = parseStatusFilter(localStorage.getItem(STATUS_FILTER_KEY));
  } catch { /* storage blocked (private mode): default All */ state.statusFilter = []; }
}

function saveStatusFilter() {
  try { localStorage.setItem(STATUS_FILTER_KEY, serializeStatusFilter(state.statusFilter)); }
  catch { /* storage blocked: filter still applies for this page */ }
}

function allFilterStatuses() {
  const statuses = new Set(FILTER_STATUS_ORDER);
  for (const s of state.statusFilter) statuses.add(s);
  for (const p of state.plans.values()) if (p.status) statuses.add(p.status);
  return [...statuses];
}

function statusFilterLabel() {
  const selected = state.statusFilter;
  if (!selected.length) return "All";
  const active = activeStatusSelection(FILTER_STATUS_ORDER);
  if (selected.length === active.length && active.every((s) => selected.includes(s))) return "Active";
  if (selected.length === 1) return STATUS_LABEL[selected[0]] || selected[0];
  return `${selected.length} statuses`;
}

function updateStatusFilterButton() {
  const label = $("#status-filter-label");
  if (label) label.textContent = statusFilterLabel();
  const btn = $("#status-filter-btn");
  if (btn) btn.title = `Status filter: ${statusFilterLabel()}`;
}

function renderStatusFilterMenu() {
  const menu = $("#status-filter-menu");
  if (!menu) return;
  const focused = document.activeElement;
  const focusKey = focused && menu.contains(focused)
    ? { value: focused.value || "", preset: focused.dataset ? focused.dataset.statusPreset || "" : "" }
    : null;
  menu.innerHTML = "";
  const presets = el("div", "status-filter-presets");
  const all = el("button", "chip tiny" + (state.statusFilter.length === 0 ? " active" : ""), "All");
  all.type = "button"; all.dataset.statusPreset = "all";
  const active = el("button", "chip tiny" + (statusFilterLabel() === "Active" ? " active" : ""), "Active");
  active.type = "button"; active.dataset.statusPreset = "active";
  presets.append(all, active);
  menu.append(presets);
  const { known, extra } = { known: FILTER_STATUS_ORDER.filter((s) => allFilterStatuses().includes(s)),
    extra: allFilterStatuses().filter((s) => !FILTER_STATUS_ORDER.includes(s)) };
  const addGroup = (title, statuses) => {
    if (!statuses.length) return;
    const group = el("div", "status-filter-group");
    if (title) group.append(el("div", "status-filter-title muted", title));
    for (const status of statuses) {
      const label = el("label", "status-option");
      const input = document.createElement("input");
      input.type = "checkbox";
      input.value = status;
      input.checked = state.statusFilter.includes(status);
      input.dataset.statusOption = "1";
      label.append(input, el("span", "", STATUS_LABEL[status] || status));
      group.append(label);
    }
    menu.append(group);
  };
  addGroup("", known);
  addGroup("Other", extra);
  updateStatusFilterButton();
  if (focusKey) {
    const target = focusKey.preset
      ? menu.querySelector(`[data-status-preset="${focusKey.preset}"]`)
      : [...menu.querySelectorAll("input[data-status-option]")].find((i) => i.value === focusKey.value);
    if (target) target.focus();
  }
}

function setStatusFilter(selected) {
  state.statusFilter = [...new Set((selected || []).filter((v) => typeof v === "string" && v))];
  saveStatusFilter();
  renderStatusFilterMenu();
  renderTable();
  if (state.view === "board") renderBoard();
}

function toggleStatusMenu(open) {
  const menu = $("#status-filter-menu");
  const btn = $("#status-filter-btn");
  if (!menu || !btn) return;
  const currentlyOpen = !menu.classList.contains("hidden");
  const want = open === undefined ? !currentlyOpen : open;
  menu.classList.toggle("hidden", !want);
  btn.setAttribute("aria-expanded", String(want));
  if (want) renderStatusFilterMenu();
}

async function loadBuild() {
  try {
    const status = await api("/build/status");
    state.build = status;
    renderBuild(status);
  } catch {
    const summary = $("#build-summary");
    if (summary) summary.textContent = "build status unavailable";
  }
}

function renderBuild(status) {
  const collected = status && status.collectedAt ? `snapshot ${ago(status.collectedAt)}` : "no snapshot yet";
  const diagnosis = (status && status.diagnosis) || {};
  const paused = diagnosis.paused && diagnosis.paused.state ? diagnosis.paused.state : "unknown";
  const quarantined = diagnosis.quarantined && diagnosis.quarantined.state ? diagnosis.quarantined.state : "unknown";
  const pushed = diagnosis.alreadyPushedDeploymentOutstanding && diagnosis.alreadyPushedDeploymentOutstanding.state
    ? diagnosis.alreadyPushedDeploymentOutstanding.state : "unknown";
  const pending = diagnosis.pendingDelivery && diagnosis.pendingDelivery.state ? diagnosis.pendingDelivery.state : "unknown";
  const demo = diagnosis.retainedDemo || {};
  const demoText = demo.state === "known" && demo.ageSeconds != null ? `${demo.ageSeconds}s` : "unknown";
  const leftovers = diagnosis.leftoverTestdb || [];
  const leftoverText = leftovers.length
    ? leftovers.map((h) => `${h.resource || "testdb"} ${h.session || ""} ${h.releaseOverdue ? "overdue" : "held"}`).join("; ")
    : "none";
  const staleText = diagnosis.stale ? "stale" : (diagnosis.unknown ? "unknown" : "fresh");
  const hb = diagnosis.heartbeat || {};
  const progress = hb.x != null && hb.y != null ? `${hb.x}/${hb.y}` : (hb.progress || "unknown");
  const eta = hb.eta || "unknown";
  const diagEl = $("#build-diagnosis");
  if (diagEl) {
    diagEl.textContent = `${staleText} · paused ${paused} · quarantined ${quarantined} · pushed/outstanding ${pushed} · pending ${pending} · leftover testdb ${leftoverText} · demo age ${demoText} · progress ${progress} · ETA ${eta}`;
  }
  const leases = (status && status.leases) || {};
  const ids = ["testdb-budget", "testdb-shared", "tv", "live-nas", "openclaw", "uat-it", "uat-it-2", "uat-image-build"];
  $("#build-leases-body").innerHTML = ids.map((id) => {
    const row = leases[id] || { empty: true, holders: [] };
    const holders = row.holders || [];
    if (!holders.length) {
      return `<tr><td><code>${id}</code></td><td class="muted">empty</td><td></td><td></td></tr>`;
    }
    return holders.map((h) => {
      const alive = h.pidAlive ? `<span class="pid-alive">alive</span>` : `<span class="pid-dead">dead</span>`;
      const since = h.acquiredAt ? `${escapeHtml(h.acquiredAt)} (${ago(h.acquiredAt)})` : "";
      return `<tr><td><code>${id}</code></td><td>${escapeHtml(h.session || "")}</td><td>${since}</td><td>${h.pid ?? ""} ${alive}</td></tr>`;
    }).join("");
  }).join("");
  const slots = (status && status.slots) || [];
  if (slots.length) {
    $("#build-stack").textContent = slots.map((s) => {
      const name = s.name || "slot";
      return s.up ? `${name} up · ${s.buildSha || "no sha"}` : `${name} down`;
    }).join(" · ");
  } else {
    const stack = (status && status.stack) || {};
    $("#build-stack").textContent = stack.up
      ? `nastv-it up · ${stack.buildSha || "no sha"}`
      : "nastv-it down";
  }
  const step = status && status.currentStep;
  const stepText = !step || step === "idle"
    ? "idle"
    : `${step.step} · ${Math.round((step.elapsedMs || 0) / 1000)}s · ${step.session || ""}`;
  $("#build-step").textContent = stepText;
  // Recent steps: the newest 10 only; the full list stays one scroll away in Problems below.
  const recent = (status && status.recentSteps) || [];
  const recentShown = recent.slice(0, 10);
  $("#build-recent").innerHTML = recentShown.length
    ? recentShown.map((s) => `<li><code>${escapeHtml(s.step)}</code> ${escapeHtml(s.phase || "")} ${s.durationMs ?? "?"}ms${s.medianMs != null ? ` · median ${Math.round(s.medianMs)}ms` : ""}${s.startedAt ? ` · start ${escapeHtml(s.startedAt)}` : ""}${s.endedAt ? ` · end ${escapeHtml(s.endedAt)}` : ""}${s.incomplete ? " · incomplete" : ""}${s.skipped ? " · skipped" : ""}</li>`).join("")
    : `<li class="muted">none yet</li>`;
  // Problems: at most 5 by default, with an explicit show-all so the header count stays
  // meaningful and a storm cannot push the board off the screen.
  const problems = (status && status.problems) || [];
  const problemShown = state.problemShowAll ? problems : problems.slice(0, 5);
  $("#build-problems").innerHTML = problemShown.length
    ? problemShown.map((p) => `<li><code>${escapeHtml(p.fingerprint)}</code> ${escapeHtml(p.title || "")}${p.seen ? ` · seen ${p.seen}` : ""}</li>`).join("")
    : `<li class="muted">none open</li>`;
  const allBtn = $("#btn-build-problems-all");
  if (allBtn) {
    allBtn.classList.toggle("hidden", problems.length <= 5);
    allBtn.textContent = state.problemShowAll ? "Show first 5" : `Show all (${problems.length})`;
  }
  // Collapsed header summary: state · current step · open problem count · snapshot age.
  const summary = $("#build-summary");
  if (summary) {
    summary.textContent = `${staleText} · ${stepText} · ${problems.length} open problem${problems.length === 1 ? "" : "s"} · ${collected}`;
  }
}

async function loadHealth() {
  try {
    state.health = await api("/health");
    const ok = state.health.providerSchema === "ok";
    $("#health-dot").className = `dot ${ok ? "ok" : "warn"}`;
    $("#health-text").textContent =
      ok ? `zcode · schema ${String(state.health.providerDetail || "").replace(/[^0-9.]/g, "")}`
         : `provider ${state.health.providerSchema}`;
    // "provider missing" on a HUB is normal: the hub runs no local agent — agents report
    // from their spokes. Say so where the amber chip is, not in a doc.
    $("#health").title = state.health.providerSchema === "missing"
      ? "This hub runs no local agent (its ZCode provider has nothing to read) — agent sessions report from spokes like legion."
      : "";
  } catch {
    $("#health-dot").className = "dot bad";
    $("#health-text").textContent = "service unreachable";
  }
}

async function loadRepos() {
  state.repos = await api("/repositories");
  // Spoke repositories (part 4): their projections carry a repository NAME (the spoke's
  // own repo), not a hub repo id — offer them in the same dropdown, filtered client-side.
  const spokeRepos = [...new Set([...(state.spokePlans || new Map()).values()].map((p) => p.repository).filter(Boolean))];
  const spokeOptions = spokeRepos
    .filter((r) => !state.repos.some((h) => h.rootPath.endsWith("/" + r)))
    .map((r) => `<option value="spoke:${r}">${escapeHtml(r)} (spoke)</option>`)
    .join("");
  const options = state.repos
    .map((r) => `<option value="${r.id}">${escapeHtml(r.rootPath)}${r.default ? " (default)" : ""}</option>`)
    .join("");
  $("#repo-filter").innerHTML = `<option value="">All repositories</option>${options}${spokeOptions}`;
  $("#repo-filter").value = state.repoFilter;
  $("#s-repo").innerHTML = options || `<option value="">register a repository first</option>`;
  const def = state.repos.find((r) => r.default) || state.repos[0];
  if (def) $("#s-repo").value = def.id;
  $("#repo-list").innerHTML = state.repos.length
    ? state.repos.map((r) =>
        `<li>${r.default ? '<span class="badge pri">default</span>' : ""}<code>${escapeHtml(r.rootPath)}</code></li>`).join("")
    : `<li class="muted">none registered yet (discovered from ZCode sessions automatically)</li>`;
}

async function loadPlans() {
  const query = state.repoFilter ? `?repo=${encodeURIComponent(state.repoFilter)}` : "";
  const rf = state.repoFilter ? `&repo=${encodeURIComponent(state.repoFilter)}` : "";
  const [plans, ready, blocked, now] = await Promise.all([
    api(`/plans${query}`),
    api(`/plans?ready=true${rf}`),
    api(`/plans?blocked=true${rf}`),
    api(`/plans?now=true${rf}`),
  ]);
  state.ready = new Set(ready.map((p) => p.id));
  state.blockedSet = new Set(blocked.map((p) => p.id));
  state.now = new Set(now.map((p) => p.id));
  for (const p of plans) state.plans.set(p.id, { ...state.plans.get(p.id), ...p });
  // The lens (part 4): spoke-projected plans are first-class board citizens — merged with
  // a worker badge, searchable/filterable like any plan. Their detail comes from the
  // projection (markdown included), their actions route to the owning spoke server-side.
  state.spokePlans = new Map();
  try {
    const overview = await api("/overview");
    for (const spoke of overview.spokes || []) {
      for (const p of spoke.plans || []) {
        const merged = { ...state.plans.get(p.id), ...p, worker: spoke.name,
          repositoryId: p.repository, updated: p.updated };
        state.spokePlans.set(p.id, merged);
        state.plans.set(p.id, merged);
      }
    }
  } catch { /* board renders hub-side only if the lens is unavailable */ }
  for (const id of [...state.plans.keys()]) {
    if (state.spokePlans.has(id)) continue;
    if (!plans.some((p) => p.id === id)) state.plans.delete(id);
  }
  renderStatusFilterMenu();
  renderTable();
  // A status change can change readiness, blocking, or "now"; keep the cached sets current.
  if (["ready", "blocked", "__now"].includes(state.filter)) {
    const suffix = state.repoFilter ? `&repo=${encodeURIComponent(state.repoFilter)}` : "";
    const [r, b, n] = await Promise.all([
      api(`/plans?ready=true${suffix}`), api(`/plans?blocked=true${suffix}`),
      api(`/plans?now=true${suffix}`),
    ]);
    state.ready = new Set(r.map((p) => p.id));
    state.blockedSet = new Set(b.map((p) => p.id));
    state.now = new Set(n.map((p) => p.id));
    renderTable();
  }
  if (state.selected) await openPlan(state.selected, { keepTab: true, quiet: true });
}

async function loadSessions() {
  try {
    // The sessions registry (sessions-now-truth-cluster): /overview's recentSessions is
    // one recency-ordered pulse across hub and spokes, each entry self-describing —
    // worker, activity status, started, and the plan it is working (planSlug).
    const overview = await api("/overview");
    const sessions = (overview.recentSessions || []).map((s) => ({
      id: s.externalId, title: s.title, repositoryId: s.repository,
      updated: s.updated, started: s.started, worker: s.worker,
      status: s.status || "", taskType: s.taskType || "", lastOutcome: s.lastOutcome || "",
      planSlug: s.planSlug || null,
    }));
    state.sessions = new Map(sessions.map((s) => [s.id, s]));
    renderSessions();
  } catch { /* non-fatal */ }
}

async function refreshPlan(id) {
  try {
    const detail = await api(`/plans/${id}`);
    const list = (await api("/plans")).find((p) => p.id === id);
    if (list) state.plans.set(id, { ...list });
    return detail;
  } catch {
    // Spoke-projected plans have no hub row: the projection cache is the truth, keep it.
    if (!state.spokePlans.has(id)) state.plans.delete(id);
    return state.plans.get(id) || null;
  }
}

const escapeHtml = (s) => String(s).replace(/[&<>"']/g, (c) =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

// ---------- plans table ----------

const NOW_EXCLUDED = ["done", "verified"];

// Claim + clash tooltips (collision-guards): the badge is one glance, the title is the
// who/when/where — the same facts the drawer's Claim section carries.
function claimTitle(p) {
  const since = p.claimedAt ? ` · since ${new Date(p.claimedAt).toLocaleString()}` : "";
  const where = p.claimWorktree || p.claimBranch ? ` · ${p.claimWorktree || "—"} · ${p.claimBranch || "—"}` : "";
  return `claimed by ${p.claimedBy}${since}${where}`;
}

function clashTitle(p) {
  const pairs = p.clashes || [];
  if (!pairs.length) return "write-scope clash";
  return pairs
    .map((c) => `${p.slug} ↔ ${c.slug}: ${(c.paths || []).join(", ")}`)
    .join(" · ");
}

function visiblePlans() {
  let plans = [...state.plans.values()];
  if (state.filter === "ready") {
    // Same definition as GET /plans?ready=true: the ready queue from the server.
    plans = plans.filter((p) => state.ready.has(p.id));
  } else if (state.filter === "blocked") {
    plans = plans.filter((p) => state.blockedSet.has(p.id));
  } else if (state.filter === "__now") {
    plans = plans.filter((p) => !NOW_EXCLUDED.includes(p.status) && state.now.has(p.id));
  }
  // `implemented` is the verification queue: an implemented plan waits for a verifier.
  if (state.repoFilter?.startsWith("spoke:")) {
    const name = state.repoFilter.slice(6);
    plans = plans.filter((p) => p.repository === name);
  }
  if (state.statusFilter.length) plans = plans.filter((p) => statusFilterMatches(p.status, state.statusFilter));
  if (state.search) {
    const q = state.search.toLowerCase();
    plans = plans.filter((p) => `${p.title || p.name || ""} ${p.name || ""} ${p.slug} ${p.description || ""} ${p.summary || ""}`.toLowerCase().includes(q));
  }
  return plans;
}

const SORT_KEYS = {
  name: (p) => (p.title || p.name || "").toLowerCase(),
  status: (p) => STATUS_ORDER.indexOf(p.status === "fixing" ? "implementing" : p.status),
  blocked: (p) => (p.blocked ? 0 : 1),
  progress: (p) => (p.progress && p.progress.total ? p.progress.checkedCount / p.progress.total : -1),
  priority: (p) => p.priority ?? 0,
  session: (p) => p.session || p.implementedBy || "",
  updated: (p) => new Date(p.updated).getTime() || 0,
};

function sortedPlans(plans) {
  const key = SORT_KEYS[state.sort] || SORT_KEYS.updated;
  const sign = state.dir === "asc" ? 1 : -1;
  return plans.sort((a, b) => {
    const ka = key(a), kb = key(b);
    const cmp = typeof ka === "string" ? ka.localeCompare(kb) : ka - kb;
    // Equal keys fall back to priority, then recency — stable and predictable.
    return sign * cmp || (b.priority ?? 0) - (a.priority ?? 0) || SORT_KEYS.updated(b) - SORT_KEYS.updated(a);
  });
}

function renderTable() {
  const plans = sortedPlans(visiblePlans());
  const body = $("#plans-body");
  body.innerHTML = "";
  for (const p of plans) body.append(planRow(p));
  $("#empty").classList.toggle("hidden", plans.length > 0);
  const total = state.plans.size;
  $("#result-count").textContent =
    plans.length === total ? `${total} plan${total === 1 ? "" : "s"}` : `${plans.length} of ${total} plans`;
  for (const th of document.querySelectorAll("#plans-table thead th")) {
    th.setAttribute("aria-sort", th.dataset.sort === state.sort
      ? (state.dir === "asc" ? "ascending" : "descending") : "none");
  }
}

function planRow(p) {
  const tr = el("tr", (p.blocked ? "blocked" : "") + (p.id === state.selected ? " selected" : ""));
  tr.dataset.id = p.id;
  tr.tabIndex = 0;
  tr.setAttribute("aria-label", `${p.title || p.name} (${STATUS_LABEL[p.status] || p.status})`);
  if (p.worker) tr.dataset.worker = p.worker;

  const name = el("td", "col-name");
  const title = el("div", "plan-title", p.title || p.name);
  if (p.worker) title.append(el("span", "badge worker", `⬡ ${p.worker}`));
  if (p.claimedBy) {
    const chip = el("span", "badge claim", `✋ ${p.claimedBy}`);
    chip.title = claimTitle(p);
    title.append(chip);
  }
  const clashCount = (p.clashes || []).length;
  if (clashCount) {
    const badge = el("span", "badge clash", `⚠ ${clashCount}`);
    badge.title = clashTitle(p);
    title.append(badge);
  }
  name.append(title);
  name.append(el("div", "plan-sub", p.worker ? `${p.slug} · ${p.repository || ""}` : p.slug));
  if (p.description) {
    const desc = el("div", "plan-desc", p.description);
    desc.title = p.description;
    name.append(desc);
  }

  const status = el("td", "col-status");
  status.append(el("span", `status status-${p.status}`, STATUS_LABEL[p.status] || p.status));

  const blocked = el("td", "col-blocked");
  if (p.blocked) {
    blocked.append(el("span", "badge blocked", "blocked"));
    if (p.blockedReason) {
      blocked.append(el("div", "why", p.blockedReason));
      blocked.title = p.blockedReason;
    }
    if (p.waitingOn) blocked.append(el("div", "why muted", `waiting on ${p.waitingOn}`));
  } else {
    blocked.append(el("span", "muted", "—"));
  }

  const progress = el("td", "col-progress");
  const total = p.progress ? p.progress.total : 0;
  const done = p.progress ? p.progress.checkedCount : 0;
  const wrap = el("div", "progress");
  const bar = el("div", "bar");
  const fill = el("i");
  fill.style.width = total ? `${Math.round((done / total) * 100)}%` : "0";
  bar.append(fill);
  wrap.append(bar, el("span", "n", total ? `${done}/${total}` : "0/0"));
  progress.append(wrap);

  const priority = el("td", "num col-priority");
  priority.textContent = p.priority ? `P${p.priority}` : "—";

  const session = el("td", "col-session");
  const sid = p.session || p.implementedBy || (p.worker ? "spoke" : null);
  if (sid) {
    // ZCode ids are "session_<hex>": the kind is the same for every row, the hex tail differs.
    const chip = el("span", "session-chip", sid.replace(/^session_/, "").slice(0, 8));
    chip.title = sid;
    session.append(chip);
  } else {
    session.append(el("span", "muted", "—"));
  }

  const updated = el("td", "col-updated updated");
  updated.textContent = ago(p.updated);
  updated.title = new Date(p.updated).toLocaleString();

  tr.append(name, status, blocked, progress, priority, session, updated);
  tr.addEventListener("click", () => openPlan(p.id));
  tr.addEventListener("keydown", (e) => {
    if (e.key === "Enter" || e.key === " ") { e.preventDefault(); openPlan(p.id); }
  });
  return tr;
}

function markSelected() {
  for (const tr of document.querySelectorAll("#plans-body tr")) {
    tr.classList.toggle("selected", tr.dataset.id === state.selected);
  }
  for (const card of document.querySelectorAll("#board-view .board-card")) {
    card.classList.toggle("selected", card.dataset.planId === state.selected);
  }
}

// ---------- activity board ----------
// The Board view renders the server's GET /dashboard snapshot — the same buckets, ordering
// and attention membership every other consumer reads. The client never re-derives a bucket:
// structural events refetch the snapshot, and a plan.updated event carries the new progress
// so a card patches in place without a refresh.

function shortSession(id) {
  return String(id || "").replace(/^session_/, "").slice(0, 8) || "—";
}

function boardItems(snapshot) {
  const lists = [
    snapshot.inProgress, snapshot.queued, snapshot.verificationQueue, snapshot.recentlyFinished,
    snapshot.attention && snapshot.attention.blocked,
    snapshot.attention && snapshot.attention.stalledInProgress,
    snapshot.attention && snapshot.attention.verificationQueue,
  ];
  return lists.flatMap((list) => (list || []));
}

function mergeBoardPlan(item) {
  const existing = state.plans.get(item.id) || {};
  state.plans.set(item.id, {
    ...existing,
    id: item.id, slug: item.slug, name: item.name, title: item.title ?? existing.title ?? "",
    description: item.description ?? existing.description ?? "",
    summary: item.summary ?? existing.summary ?? "",
    userImpact: item.userImpact ?? existing.userImpact ?? "",
    origin: item.origin ?? existing.origin ?? "",
    status: item.status, priority: item.priority,
    blocked: item.blocked, blockedReason: item.blockedReason, waitingOn: item.waitingOn ?? null,
    landedSha: item.landedSha ?? existing.landedSha ?? null,
    deployedSha: item.deployedSha ?? existing.deployedSha ?? null,
    deployRunId: item.deployRunId ?? existing.deployRunId ?? null,
    verifiedBy: item.verifiedBy ?? existing.verifiedBy ?? null,
    verifiedAt: item.verifiedAt ?? existing.verifiedAt ?? null,
    doneAt: item.doneAt ?? existing.doneAt ?? null,
    session: item.session ? item.session.id : null,
    implementedBy: item.implementedBy ?? existing.implementedBy ?? null,
    claimedBy: item.claimedBy ?? null,
    claimedAt: item.claimedAt ?? null,
    claimWorktree: item.claimWorktree ?? null,
    claimBranch: item.claimBranch ?? null,
    writeScope: item.writeScope ?? existing.writeScope ?? null,
    clashes: item.clashes ?? existing.clashes ?? null,
    progress: item.progress,
    version: item.version ?? existing.version,
    updated: item.updated,
    repositoryId: item.repositoryId || existing.repositoryId,
    worker: item.worker ?? existing.worker,
    finishedAt: item.finishedAt ?? null,
  });
}

async function loadDashboard() {
  try {
    const snapshot = await api("/dashboard");
    state.dashboard = snapshot;
    for (const item of boardItems(snapshot)) mergeBoardPlan(item);
    if (state.view === "board") renderBoard();
  } catch (e) {
    console.warn("[dashboard] snapshot load failed", e);
    const summary = $("#board-summary");
    if (summary) summary.textContent = `Dashboard unavailable — ${e.message}. The next event retries.`;
  }
}

function scheduleBoardRefresh() {
  if (state.view !== "board") return;
  clearTimeout(state.boardRefreshTimer);
  state.boardRefreshTimer = setTimeout(() => { void loadDashboard(); }, 120);
}

function patchBoardProgress(planId, progress, version) {
  const next = progress
    ? { checkedCount: progress.checkedCount ?? progress.checked ?? 0, total: progress.total ?? 0 }
    : null;
  if (next || version !== undefined) {
    if (state.dashboard) {
      for (const item of boardItems(state.dashboard)) {
        if (item.id !== planId) continue;
        if (next) item.progress = { ...next };
        if (version !== undefined) item.version = version;
      }
      if (state.view === "board") renderBoard();
    }
    const plan = state.plans.get(planId);
    if (plan) {
      if (next) plan.progress = { ...next };
      if (version !== undefined) plan.version = version;
      renderTable();
    }
  }
}

function setView(view) {
  state.view = view;
  const board = view === "board";
  $("#board").classList.toggle("board-mode", board);
  $("#table-wrap").classList.toggle("hidden", board);
  $("#board-view").classList.toggle("hidden", !board);
  $("#btn-view-table").classList.toggle("active", !board);
  $("#btn-view-board").classList.toggle("active", board);
  $("#btn-view-table").setAttribute("aria-pressed", String(!board));
  $("#btn-view-board").setAttribute("aria-pressed", String(board));
  if (board) void loadDashboard();
  else renderTable();
}

function boardProgressEl(item) {
  const progress = item.progress || { checkedCount: 0, total: 0 };
  const wrap = el("div", "progress");
  const bar = el("div", "bar");
  const fill = el("i");
  fill.style.width = progress.total ? `${Math.round((progress.checkedCount / progress.total) * 100)}%` : "0";
  bar.append(fill);
  wrap.append(bar, el("span", "n", progress.total ? `${progress.checkedCount}/${progress.total}` : "0/0"));
  return wrap;
}

function boardCard(item, kind) {
  const card = el("div", "board-card");
  card.dataset.planId = item.id;
  card.dataset.bucket = kind;
  card.tabIndex = 0;
  card.setAttribute("role", "button");
  card.setAttribute("aria-label", `${item.title || item.name} (${STATUS_LABEL[item.status] || item.status})`);
  if (item.id === state.selected) card.classList.add("selected");

  const head = el("div", "card-head");
  if (item.rank) head.append(el("span", "rank-badge", `#${item.rank}`));
  if (item.priority) head.append(el("span", "badge pri", `P${item.priority}`));
  if (item.worker) head.append(el("span", "badge worker", `⬡ ${item.worker}`));
  if (item.claimedBy) {
    const chip = el("span", "badge claim", `✋ ${item.claimedBy}`);
    chip.title = claimTitle(item);
    head.append(chip);
  }
  if (item.clashes && item.clashes.length) {
    const badge = el("span", "badge clash", `⚠ ${item.clashes.length}`);
    badge.title = clashTitle(item);
    head.append(badge);
  }
  if (item.stalled) head.append(el("span", "badge stalled", "stalled"));
  if (item.blocked) head.append(el("span", "badge blocked", "blocked"));
  head.append(el("span", `status status-${item.status}`, STATUS_LABEL[item.status] || item.status));
  card.append(head);

  card.append(el("div", "card-title", item.title || item.name));
  card.append(el("div", "card-sub", item.worker ? `${item.slug} · ${item.repositoryId || ""}` : item.slug));
  if (item.description) {
    const desc = el("div", "card-desc", item.description);
    desc.title = item.description;
    card.append(desc);
  }
  card.append(boardProgressEl(item));

  if (kind === "progress") {
    const session = item.session;
    if (session) {
      const line = el("div", "card-line");
      line.append(el("span", `session-state ${session.live ? "live" : "quiet"}`,
        session.live ? "live session" : `session ${session.status || "idle"}`));
      line.append(el("span", "session-chip", shortSession(session.id)));
      if (session.updated) line.append(el("span", "muted", `last seen ${ago(session.updated)}`));
      card.append(line);
      if (session.title) card.append(el("div", "card-note", session.title));
    } else {
      card.append(el("div", "card-line muted", "no linked session — stalled"));
    }
  }
  if (kind === "queued" || kind === "blocked") {
    // Ready-queue hint (collision-guards R1): a claimed plan in the lane is only there
    // because the reader asked to include claimed rows — say who holds it.
    if (item.claimedBy) {
      card.append(el("div", "card-note warn",
        `claimed by ${item.claimedBy} — excluded from the default ready queue`));
    }
    if (item.unmetDependencies && item.unmetDependencies.length) {
      card.append(el("div", "card-note warn",
        "waiting on " + item.unmetDependencies.map((d) => `${d.slug} (${d.status})`).join(", ")));
    }
    if (item.dependencies && item.dependencies.length) {
      card.append(el("div", "card-note muted", "deps: " + item.dependencies
        .map((d) => `${d.slug}${d.met ? " ✓" : ` (${d.status})`}`).join(", ")));
    }
  }
  if (kind === "blocked" && item.blockedReason) card.append(el("div", "card-note warn", item.blockedReason));
  if (kind === "verification") {
    if (item.implementedBy) card.append(el("div", "card-line muted", `implemented by ${shortSession(item.implementedBy)}`));
    card.append(el("div", "card-line muted", `waiting ${ago(item.updated)}`));
  }
  if (kind === "finished") {
    card.append(el("div", "card-line muted", item.finishedAt ? `finished ${ago(item.finishedAt)}` : "finished"));
  }
  if (kind === "stalled") {
    const session = item.session;
    if (session) {
      card.append(el("div", "card-note muted",
        `session ${shortSession(session.id)} · ${session.live ? "live" : (session.status || "idle")}`
        + (session.updated ? ` · last seen ${ago(session.updated)}` : "")));
    } else {
      card.append(el("div", "card-note muted", "no linked session"));
    }
  }

  card.addEventListener("click", () => { void openPlan(item.id); });
  card.addEventListener("keydown", (e) => {
    if (e.key === "Enter" || e.key === " ") { e.preventDefault(); void openPlan(item.id); }
  });
  return card;
}

function renderLane(listId, countId, list, total, kind, emptyText) {
  const box = $(`#${listId}`);
  box.innerHTML = "";
  const items = list || [];
  $(`#${countId}`).textContent = String(total ?? items.length);
  if (!items.length) { box.append(el("div", "lane-empty muted", emptyText)); return; }
  for (const item of items) box.append(boardCard(item, kind));
  if ((total ?? items.length) > items.length) {
    box.append(el("div", "lane-empty muted", `showing the first ${items.length} of ${total}`));
  }
}

function boardFilteredLists(d) {
  const keep = (item) => statusFilterMatches(item.status, state.statusFilter);
  const attention = d.attention || {};
  return {
    inProgress: (d.inProgress || []).filter(keep),
    queued: (d.queued || []).filter(keep),
    verificationQueue: (d.verificationQueue || []).filter(keep),
    recentlyFinished: (d.recentlyFinished || []).filter(keep),
    blocked: (attention.blocked || []).filter(keep),
    stalled: (attention.stalledInProgress || []).filter(keep),
    attentionVerification: (attention.verificationQueue || []).filter(keep),
  };
}

function renderAttention(filtered, attentionCount) {
  const strip = $("#attention-strip");
  strip.innerHTML = "";
  const blocked = filtered.blocked || [];
  const stalled = filtered.stalled || [];
  const verification = filtered.attentionVerification || [];
  const allAttention = (state.dashboard && state.dashboard.attention) || {};
  const clashes = allAttention.clashes || [];
  const head = el("div", "attention-head");
  head.append(el("h2", "", "Attention"));
  head.append(el("span", "lane-count", String(attentionCount ?? 0)));
  strip.append(head);
  if (!blocked.length && !stalled.length && !verification.length && !clashes.length) {
    strip.append(el("div", "muted", "Nothing needs attention."));
    return;
  }
  const group = (title, list, kind) => {
    if (!list.length) return;
    const wrap = el("div", "attention-group");
    wrap.append(el("div", "attention-title", `${title} (${list.length})`));
    const cards = el("div", "attention-cards");
    for (const item of list.slice(0, 8)) cards.append(boardCard(item, kind));
    if (list.length > 8) cards.append(el("div", "muted", `+${list.length - 8} more — see the lanes`));
    wrap.append(cards);
    strip.append(wrap);
  };
  group("Blocked", blocked, "blocked");
  group("Stalled in progress", stalled, "stalled");
  group("Verification queue", verification, "verification");
  // Scope clashes (collision-guards R2) are pairs, not plan cards: one line per pair with
  // the overlapping paths, each side a link into its plan.
  if (clashes.length) {
    const wrap = el("div", "attention-group");
    wrap.append(el("div", "attention-title", `Scope clashes (${clashes.length})`));
    const list = el("ul", "deps");
    for (const pair of clashes.slice(0, 8)) {
      const li = el("li");
      const a = el("a", "", `${pair.planSlug}`);
      a.href = "#";
      a.className = "session-plan";
      a.dataset.slug = pair.planSlug;
      li.append(a, document.createTextNode(` ↔ `));
      const b = el("a", "", `${pair.otherPlanSlug}`);
      b.href = "#";
      b.className = "session-plan";
      b.dataset.slug = pair.otherPlanSlug;
      li.append(b, document.createTextNode(` — ${(pair.paths || []).join(", ")}`));
      list.append(li);
    }
    wrap.append(list);
    strip.append(wrap);
  }
}

function renderBoard() {
  const d = state.dashboard;
  if (!d) return;
  const counts = d.counts || {};
  const minutes = d.finishedMinutes ?? 30;
  const filtering = state.statusFilter.length > 0;
  const filtered = boardFilteredLists(d);
  const shown = {
    inProgress: filtering ? filtered.inProgress.length : (counts.inProgress ?? filtered.inProgress.length),
    queued: filtering ? filtered.queued.length : (counts.queued ?? filtered.queued.length),
    verificationQueue: filtering ? filtered.verificationQueue.length : (counts.verificationQueue ?? filtered.verificationQueue.length),
    recentlyFinished: filtering ? filtered.recentlyFinished.length : (counts.recentlyFinished ?? filtered.recentlyFinished.length),
    attention: filtering
      ? new Set([...filtered.blocked, ...filtered.stalled, ...filtered.attentionVerification].map((i) => i.id)).size
      : (counts.attention ?? 0),
  };
  $("#board-summary").textContent =
    `${shown.inProgress} in progress · ${shown.queued} queued · `
    + `${shown.verificationQueue} in verification · ${shown.recentlyFinished} finished in last ${minutes} min · `
    + `${shown.attention} need attention`
    + (filtering ? ` · status filter: ${statusFilterLabel()} (counts match the filter)` : "");
  const windowLabel = $("#recently-finished-window");
  if (windowLabel) windowLabel.textContent = `last ${minutes} min`;
  renderLane("cards-in-progress", "count-in-progress", filtered.inProgress, shown.inProgress, "progress",
    filtering ? "Nothing in progress matches the status filter." : "Nothing in progress.");
  renderLane("cards-queued", "count-queued", filtered.queued, shown.queued, "queued",
    filtering ? "No ready work matches the status filter." : "No ready work queued.");
  renderLane("cards-verification", "count-verification", filtered.verificationQueue, shown.verificationQueue, "verification",
    filtering ? "Nothing in the verification queue matches the status filter." : "Verification queue is empty.");
  renderLane("cards-recently-finished", "count-recently-finished", filtered.recentlyFinished, shown.recentlyFinished, "finished",
    filtering ? `Nothing finished in the last ${minutes} min matches the status filter.` : `Nothing finished in the last ${minutes} min.`);
  renderAttention(filtered, shown.attention);
  markSelected();
}

// ---------- sessions ----------

function renderSessions() {
  // The pulse, not the archive: who, what, activity status, since→last-seen, and the plan
  // link where the session is the plan's session of record. Entries quiet for over a week
  // render muted — old noise must not read as motion.
  const WEEK = 7 * 24 * 60 * 60 * 1000;
  const quiet = (s) => s.updated && (Date.now() - new Date(s.updated).getTime()) > WEEK;
  const list = [...state.sessions.values()]
    .sort((a, b) => new Date(b.updated || b.timeUpdated) - new Date(a.updated || a.timeUpdated))
    .slice(0, 15);
  $("#sessions").innerHTML = list.length
    ? list.map((s) => {
        const when = ago(s.updated || s.timeUpdated);
        const since = s.started ? `since ${new Date(s.started).toLocaleDateString()} · ` : "";
        const who = s.worker ? `${s.worker} · ` : "";
        const plan = s.planSlug
          ? ` · <a href="#" class="session-plan" data-slug="${escapeHtml(s.planSlug)}">${escapeHtml(s.planSlug)}</a>`
          : "";
        const cls = quiet(s) ? "st idle" : "st active";
        return `<li class="${quiet(s) ? "muted" : ""}" title="${escapeHtml(s.repositoryId || "")}">
          <span class="${cls}">${escapeHtml(who + (s.status || "session"))}</span>
          <span class="name">${escapeHtml(s.title || s.id || "")}</span>
          <span class="muted">${escapeHtml(s.repositoryId || "")} · ${since}${when}${plan}</span></li>`;
      }).join("")
    : `<li class="muted">no sessions yet</li>`;
}

// ---------- activity ----------

function describe(evt) {
  const p = evt.payload || {};
  const type = evt.type;
  const detail = [];
  // Enriched spoke events carry the worker: name the actor machine, not just the slug.
  const who = p.workerId ? (state.workers.find((w) => w.id === p.workerId)?.name || p.workerId.slice(0, 8)) : null;
  if (who) detail.push(`${who}:`);
  if (type.startsWith("plan.")) {
    if (type === "plan.status_changed" || type === "plan.bulk_status_changed") {
      const house = type === "plan.bulk_status_changed" ? "[housekeeping] " : "";
      detail.push(`${house}${p.slug || p.name}: ${p.fromStatus || p.from} → ${p.toStatus || p.to}`);
      detail.push(`by ${p.actor || p.actorType}${p.actorHarness ? ` (${p.actorHarness})` : ""}`);
      if (p.command) detail.push(p.command);
      if (p.note) detail.push(`“${p.note}”`);
      if (p.separationOfDutiesWarning) detail.push("⚠ separation-of-duties");
    } else if (type === "plan.metadata_changed") {
      detail.push(`${p.slug || p.name}: metadata ${Array.isArray(p.changed) ? p.changed.join(", ") : "updated"}`);
      detail.push(`by ${p.actor || p.actorType}${p.actorHarness ? ` (${p.actorHarness})` : ""}`);
    } else if (type === "plan.superseded") {
      detail.push(`[housekeeping] ${p.slug}: superseded by ${p.supersededBy && (p.supersededBy.slug || p.supersededBy.id) || "?"}`);
    } else if (type === "plan.reconciled") {
      detail.push(`[housekeeping] ${p.slug || p.name || p.planId}: ${p.reason || "reconciled"}`);
    } else if (type === "plan.outcome_recorded") {
      detail.push(`${p.slug}: outcome recorded`);
      if (p.landedSha) detail.push(`landed ${String(p.landedSha).slice(0, 8)}`);
      if (p.deployedSha || p.deployRunId) detail.push(`live ${String(p.deployedSha || p.deployRunId).slice(0, 8)}`);
    } else if (type === "plan.blocked" || type === "plan.unblocked") {
      detail.push(`${p.slug}: ${type === "plan.blocked" ? "blocked" : "unblocked"}`);
      if (p.reason) detail.push(`“${p.reason}”`);
      if (p.waitingOn) detail.push(`waiting on ${p.waitingOn}`);
      if (p.actorHarness) detail.push(`by ${p.actorHarness}`);
    } else if (type === "plan.claimed") {
      detail.push(`${p.slug}: claimed by ${p.holder || p.actor}`);
      if (p.worktree || p.branch) detail.push(`${p.worktree || "—"} · ${p.branch || "—"}`);
    } else if (type === "plan.released") {
      detail.push(`${p.slug}: claim released${p.holder ? ` (was ${p.holder})` : ""}`);
      if (p.stale) detail.push("stale claim");
    } else if (type === "plan.write_scope_changed") {
      detail.push(`${p.slug}: write scope ${Array.isArray(p.writeScope) && p.writeScope.length
        ? p.writeScope.join(", ") : "cleared"}`);
    } else if (type === "plan.updated") {
      detail.push(`${p.slug} edited → v${p.version}`);
      if (p.progress) detail.push(`${p.progress.checkedCount ?? p.progress.checked}/${p.progress.total} steps`);
    } else {
      detail.push(`${p.slug || p.name || p.planId}${p.status ? ` (${p.status})` : ""}`);
    }
  } else if (type.startsWith("session.")) {
    detail.push(p.title || p.sessionId);
    if (p.status) detail.push(p.status);
  } else if (type === "hook.rejected") {
    detail.push(p.reason);
  } else {
    detail.push("");
  }
  return detail.filter(Boolean).join(" · ");
}

let lastEventAt = Date.now();

async function backfillActivity() {
  // Reload-proof history: fetch the recent tail once at boot so the panel survives reloads.
  try {
    const last = state.lastSeq || 0;
    const from = Math.max(0, last - 50);
    const doc = await api(`/events?sinceSeq=${from}`);
    const rows = Array.isArray(doc) ? doc : (doc.events || []);
    for (const evt of rows.slice().reverse()) addActivity({ ...evt, quiet: true }, { silent: true });
  } catch { /* live events still fill the panel */ }
}

function isBuildEvent(evt) {
  return Boolean(evt && typeof evt.type === "string" && evt.type.startsWith("build."));
}

// Breakdown of what is in view (visible events only): build.* rows are excluded unless the
// operator turned "Show build activity" on, so the raw build firehose cannot dominate it.
function renderActivityBreakdown() {
  const node = $("#activity-breakdown");
  if (!node) return;
  const counts = {};
  for (const li of $("#activity-list").children) {
    const kind = li.dataset.kind || "other";
    counts[kind] = (counts[kind] || 0) + 1;
  }
  const order = ["plan", "session", "build", "rejected", "other"];
  const parts = order.filter((k) => counts[k]).map((k) => `${counts[k]} ${k}`);
  node.textContent = parts.length ? `in view: ${parts.join(" · ")}` : "in view: nothing yet";
}

function addActivity(evt, { silent = false } = {}) {
  // Build activity is hidden by default (the build monitor is a separate panel); the toggle
  // reveals it and backfills the recent tail.
  if (!state.showBuildActivity && isBuildEvent(evt)) return;
  const list = $("#activity-list");
  if (evt.seq != null && list.querySelector(`li[data-seq="${evt.seq}"]`)) return;
  const kind = evt.type.startsWith("plan.") ? "plan"
    : evt.type.startsWith("session.") ? "session"
    : isBuildEvent(evt) ? "build"
    : evt.type === "hook.rejected" ? "rejected" : "other";
  const li = el("li", kind);
  li.dataset.seq = evt.seq;
  li.dataset.kind = kind;
  const head = el("div");
  head.append(el("span", "t", clock(evt.at) + " "));
  head.append(el("span", "type", evt.type));
  const body = el("div", "", describe(evt));
  const details = el("details");
  details.append(el("summary", "", "payload"));
  const pre = el("pre", "", JSON.stringify(evt.payload, null, 2));
  details.append(pre);
  li.append(head, body, details);
  list.prepend(li);
  while (list.children.length > 200) list.lastChild.remove();
  if (!silent && isClosed($("#activity-panel"))) setUnread(state.unread + 1);
  renderActivityBreakdown();
}

// ---------- panels (activity slide-over + plan fly-out) ----------

const isClosed = (node) => node.classList.contains("hidden");

function syncScrim() {
  $("#scrim").classList.toggle("hidden", isClosed($("#drawer")) && isClosed($("#activity-panel")));
}

function setActivity(open) {
  const panel = $("#activity-panel");
  panel.classList.toggle("hidden", !open);
  panel.setAttribute("aria-hidden", String(!open));
  $("#btn-activity").setAttribute("aria-expanded", String(open));
  if (open) setUnread(0);
  syncScrim();
}

function toggleActivity() {
  setActivity(isClosed($("#activity-panel")));
}

function setUnread(n) {
  state.unread = n;
  const badge = $("#activity-count");
  badge.textContent = n > 99 ? "99+" : String(n);
  badge.classList.toggle("hidden", n === 0);
}

function closeDrawer() {
  $("#drawer").classList.add("hidden");
  state.selected = null;
  markSelected();
  syncScrim();
}

function applyEvent(evt, { silent = false } = {}) {
  // Dedupe (replay overlap + polling) strictly by seq.
  if (evt.seq <= state.lastSeq && !silent) {
    const existing = $(`#activity-list li[data-seq="${evt.seq}"]`);
    if (existing) return;
  }
  state.lastSeq = Math.max(state.lastSeq, evt.seq);
  lastEventAt = Date.now();
  $("#conn-seq").textContent = `seq ${state.lastSeq}`;
  if (!silent) addActivity(evt);

  const p = evt.payload || {};
  switch (evt.type) {
    case "plan.updated":
      // Progress/version patch from the payload: a board card updates in place without a
      // snapshot refetch (the event already carries the new step counts and version).
      patchBoardProgress(p.planId, p.progress, p.version);
      void refreshPlan(p.planId).then(() => {
        renderTable();
        if (state.selected === p.planId && !document.querySelector("#drawer").classList.contains("hidden")) {
          void openPlan(p.planId, { keepTab: true, quiet: true });
        }
      });
      break;
    case "plan.created":
    case "plan.status_changed":
    case "plan.bulk_status_changed":
    case "plan.reconciled":
    case "plan.metadata_changed":
    case "plan.outcome_recorded":
    case "plan.superseded":
    case "plan.session_linked":
    case "plan.blocked":
    case "plan.unblocked":
    case "plan.claimed":
    case "plan.released":
    case "plan.write_scope_changed":
      // Structural moves: the board refetches the server snapshot — bucket membership and
      // queue ranks are server rules and are never re-derived in the browser.
      scheduleBoardRefresh();
      void refreshPlan(p.planId).then(() => {
        renderTable();
        if (state.selected === p.planId && !document.querySelector("#drawer").classList.contains("hidden")) {
          void openPlan(p.planId, { keepTab: true, quiet: true });
        }
      });
      break;
    case "session.created":
    case "session.updated":
      scheduleBoardRefresh();
      loadSessions();
      void backfillActivity();
      break;
    case "build.snapshot":
    case "build.step":
    case "build.problem":
      void loadBuild();
      break;
    default:
      break;
  }
}

// ---------- event stream ----------

function setConn(kind, text) {
  state.conn = kind;
  $("#conn-dot").className = `dot ${kind}`;
  $("#conn-text").textContent = text;
}

// Every type this build knows how to handle. Anything else is treated as a V2/extension type.
const KNOWN_EVENTS = [
  "session.created", "session.updated", "plan.created", "plan.updated", "plan.status_changed",
  "plan.session_linked", "plan.blocked", "plan.unblocked", "hook.rejected",
  "plan.claimed", "plan.released", "plan.write_scope_changed",
  "plan.bulk_status_changed", "plan.reconciled", "plan.metadata_changed",
  "plan.outcome_recorded", "plan.superseded",
  "build.snapshot", "build.step", "build.problem",
];
let watchUnknownTypes = null;
let maxSeenSeq = 0;

async function scanForUnknownTypes() {
  try {
    const res = await api(`/events?sinceSeq=${maxSeenSeq}`);
    const unknown = res.events.filter((e) => !KNOWN_EVENTS.includes(e.type) && e.seq > (Number(maxSeenSeq) || 0));
    for (const evt of unknown) applyEvent(evt);
    maxSeenSeq = Math.max(maxSeenSeq, res.lastSeq || 0);
  } catch { /* offline: the reconnect path reports it */ }
}

function connectStream() {
  state.stream?.close();
  clearInterval(state.pollTimer);
  clearInterval(watchUnknownTypes);
  const source = new EventSource(`/events?lastEventId=${state.lastSeq}`);
  state.stream = source;
  setConn("polling", "events: connecting…");

  source.onopen = () => {
    const wasDown = state.conn === "offline" || state.conn === "polling";
    setConn("live", "events: live");
    clearInterval(state.pollTimer);
    // A reconnect may have skipped or raced a structural event while the stream was down:
    // refetch the whole board snapshot so the lanes agree with the server again.
    if (wasDown) scheduleBoardRefresh();
  };
  // EventSource only surfaces named events, and the server names each event by its type, so
  // listen for both the known types and the default (unnamed) channel — the latter is how a
  // future type (V2 conversations) still reaches the activity panel with no code change.
  const handler = (msg) => {
    let payload = {};
    try { payload = JSON.parse(msg.data); } catch { payload = { raw: msg.data }; }
    const seq = Number(msg.lastEventId || 0);
    const type = msg.type || "message";
    maxSeenSeq = Math.max(maxSeenSeq, seq);
    applyEvent({ seq, type, payload, at: new Date().toISOString() });
  };
  for (const t of KNOWN_EVENTS) source.addEventListener(t, handler);
  // Events whose type arrived after this build are still surfaced: a slow poll watches for
  // event types the named listeners cannot see, so V2 types show up in the panel untouched.
  watchUnknownTypes = setInterval(scanForUnknownTypes, 5000);

  source.onerror = () => {
    if (state.conn === "live" || state.conn === "polling") {
      setConn("offline", "events: reconnecting…");
      if (source.readyState === EventSource.CLOSED) reconnectWithCursor();
      startPolling();
    }
  };
}

// EventSource reconnects on its own; when it gives up (CLOSED) we poll until it is back.
function startPolling() {
  clearInterval(state.pollTimer);
  state.pollTimer = setInterval(async () => {
    try {
      const res = await api(`/events?sinceSeq=${state.lastSeq}`);
      for (const evt of res.events) applyEvent(evt);
      if (state.conn !== "live") {
        setConn("polling", "events: polling");
        // Probe SSE readiness; when it opens, onopen flips us back to live.
        if (!state.stream || state.stream.readyState === EventSource.CLOSED) {
          const probe = new EventSource(`/events?lastEventId=${state.lastSeq}`);
          probe.onopen = () => { probe.close(); connectStream(); };
          probe.onerror = () => probe.close();
        }
      }
    } catch {
      setConn("offline", "events: offline");
    }
  }, 2000);
}

function reconnectWithCursor() {
  // Repeated seqs are harmless: EventSource sends Last-Event-ID, and applyEvent dedupes.
  state.stream?.close();
  setTimeout(connectStream, 300);
}

// ---------- drawer ----------

function renderDrawerDescription(plan) {
  const node = $("#d-description");
  if (!node) return;
  const text = (plan.description || "").trim();
  node.textContent = text;
  node.title = text;
  node.classList.toggle("hidden", !text);
}

async function openPlan(id, { keepTab = false, quiet = false } = {}) {
  const plan = state.plans.get(id);
  if (!plan) return;
  state.selected = id;
  if (!keepTab) state.tab = "content";
  $("#drawer").classList.remove("hidden");
  markSelected();
  syncScrim();
  $("#d-name").textContent = plan.title || plan.name;
  renderDrawerDescription(plan);
  const repo = state.repos.find((r) => r.id === plan.repositoryId) || {};
  $("#d-meta").textContent = [plan.slug, repo.rootPath || "", STATUS_LABEL[plan.status] || plan.status,
    `v${plan.version}`, `updated ${ago(plan.updated)}`].filter(Boolean).join(" · ");

  let detail;
  if (plan.worker) {
    // Spoke-projected plan: the hub store has no row — the projection IS the detail
    // (markdown rides the snapshot), and actions route to the owning spoke server-side.
    // R2: still ask GET /plans/{id} for the linked write-ups + history (evidence), falling
    // back to the projection if the hub cannot answer.
    detail = {
      history: [], dependencies: plan.dependsOn || [], dependsOn: plan.dependsOn || [],
      unblocks: plan.unblocks || [], supersedes: plan.supersedes || [],
      supersededBy: plan.supersededBy || [], writeups: [],
    };
    try { detail = await api(`/plans/${id}`); }
    catch { /* projection is the fallback detail */ }
    if (!quiet) toast(`This plan lives on spoke ${plan.worker} — actions below execute there, attributed to you.`, "info");
    if (detail) {
      if (detail.description) { plan.description = detail.description; renderDrawerDescription(plan); }
      if (detail.progress) plan.progress = detail.progress;
    }
    $("#d-meta").textContent = [plan.slug, `spoke: ${plan.worker}`, plan.repository || "",
      STATUS_LABEL[plan.status] || plan.status, `updated ${ago(plan.updated)}`].filter(Boolean).join(" · ");
    const markdown = detail && detail.content ? detail.content : plan.markdown;
    $("#d-content").innerHTML = markdown ? renderMarkdown(markdown) : "<p class='muted'>no content in projection</p>";
  } else {
    try {
      [detail] = await Promise.all([api(`/plans/${id}`), (async () => {
        if (state.tab !== "content") return;
        const content = await api(`/plans/${id}/content`).catch(() => null);
        $("#d-content").innerHTML = content ? renderMarkdown(content) : "<p class='muted'>no content</p>";
      })()]);
      if (detail && detail.description && detail.description !== plan.description) {
        plan.description = detail.description;
        state.plans.set(id, { ...plan, description: detail.description });
        renderDrawerDescription(plan);
      }
    } catch (e) {
      if (!quiet) toast(e.message, "error");
      return;
    }
  }

  renderActions(plan, detail);
  renderClaim(plan, detail);
  $("#d-priority").value = plan.priority ?? 0;
  renderHistory(detail.history || []);
  renderEvidence(plan, detail);
  renderReportMetadata(plan, detail);
  const deps = (detail.dependencies && detail.dependencies.length)
    ? detail.dependencies
    : (detail.dependsOn && detail.dependsOn.length ? detail.dependsOn : (plan.dependsOn || []));
  renderDeps(deps, detail);
  renderRelations(detail, plan);
  showTab(id, state.tab);
}

/// The implement claim (collision-guards R1): who holds it, where the work happens, the
/// declared write scope, and the release control. The server is the authority — releasing a
/// foreign live claim is refused verbatim in the warnings box.
function renderClaim(plan, detail) {
  const box = $("#d-claim");
  if (!box) return;
  box.innerHTML = "";
  const claimedBy = detail?.claimedBy ?? plan.claimedBy;
  const claimedAt = detail?.claimedAt ?? plan.claimedAt;
  const worktree = detail?.claimWorktree ?? plan.claimWorktree;
  const branch = detail?.claimBranch ?? plan.claimBranch;
  const scope = detail?.writeScope ?? plan.writeScope;
  const clashes = detail?.clashes ?? plan.clashes;

  if (!claimedBy) {
    box.append(el("p", "muted", "Unclaimed — no agent is implementing this plan."));
  } else {
    const line = el("p");
    line.append(el("span", "badge claim", `✋ ${claimedBy}`));
    if (claimedAt) {
      line.append(document.createTextNode(` · since ${ago(new Date(claimedAt).toISOString())}`));
      line.title = new Date(claimedAt).toLocaleString();
    }
    box.append(line);
    if (worktree || branch) {
      box.append(el("div", "muted", `${worktree || "—"} · ${branch || "—"}`));
    }
    const release = el("button", "btn tiny", "Release claim");
    release.dataset.action = "release";
    release.addEventListener("click", async () => {
      const note = prompt("Release note (why the claim is going away):") ?? "";
      await run(async () => {
        const result = await api(`/plans/${plan.id}/release`, {
          method: "POST",
          body: JSON.stringify({ note, by: "andy" }),
        });
        return result;
      });
    });
    box.append(release);
  }
  if (Array.isArray(scope) && scope.length) {
    const scopeLine = el("div", "muted");
    scopeLine.append(el("strong", "", "write scope: "));
    scopeLine.append(document.createTextNode(scope.join(", ")));
    box.append(scopeLine);
  }
  if (clashes && clashes.length) {
    const warn = el("div", "card-note warn");
    warn.append(el("strong", "", "⚠ scope clashes: "));
    warn.append(document.createTextNode(clashes
      .map((c) => `${c.slug} (${(c.paths || []).join(", ")})`).join(" · ")));
    box.append(warn);
  }
}

/// One tab authority: openPlan and the click handler must agree, or a new tab silently
/// renders blank (Linda found it — the click path predating the Messages tab).
function showTab(id, tab) {
  for (const btn of document.querySelectorAll(".tab")) btn.classList.toggle("active", btn.dataset.tab === tab);
  $("#d-content").classList.toggle("hidden", tab !== "content");
  $("#d-history").classList.toggle("hidden", tab !== "history");
  $("#d-messages").classList.toggle("hidden", tab !== "messages");
  $("#d-evidence").classList.toggle("hidden", tab !== "evidence");
  if (tab === "messages") void renderMessages(id);
}

async function renderMessages(planId) {
  const thread = $("#messages-thread");
  try {
    const messages = await api(`/plans/${planId}/messages`);
    thread.innerHTML = messages.length
      ? messages.map((m) => `<div class="message">
          <div class="msg-head"><span class="msg-author">${escapeHtml(m.author)}</span>
          <span class="muted">${escapeHtml(ago(m.createdAt))}${m.delivered ? " · delivered" : " · pending delivery"}</span></div>
          <div class="msg-body">${escapeHtml(m.body)}</div>
        </div>`).join("")
      : `<p class="muted">No messages yet — write to the agent below; it reaches them at their next prompt.</p>`;
  } catch (e) {
    thread.innerHTML = `<p class="muted">messages unavailable: ${escapeHtml(e.message)}</p>`;
  }
}

$("#message-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const id = state.selected;
  const body = $("#message-body").value.trim();
  if (!id || !body) return;
  await run(async () => {
    await api(`/plans/${id}/messages`, { method: "POST", body: JSON.stringify({ body }) });
    $("#message-body").value = "";
    await renderMessages(id);
    return "message sent";
  });
});

function renderActions(plan, detail) {
  const box = $("#d-actions");
  box.innerHTML = "";
  $("#d-warnings").classList.add("hidden");

  const available = ACTIONS.filter((a) => a.from.includes(plan.status));
  if (!available.length) box.append(el("p", "muted", "No further actions from this state."));
  for (const action of available) {
    const btn = el("button", "btn", action.label);
    btn.dataset.action = action.id;
    btn.addEventListener("click", () => performAction(plan, action));
    box.append(btn);
  }

  const blockBox = $("#d-block");
  blockBox.innerHTML = "";
  if (plan.blocked) {
    blockBox.append(el("p", "", `Blocked: ${plan.blockedReason || "(no reason)"}`));
    const unblock = el("button", "btn", "Unblock");
    unblock.dataset.action = "unblock";
    unblock.addEventListener("click", async () => {
      const resolution = prompt("Resolution note (optional):") ?? "";
      await run(() => uiTransition(plan, "unblock", resolution));
    });
    blockBox.append(unblock);
  } else {
    const reason = el("input", "");
    reason.placeholder = "what is blocking?";
    reason.id = "d-block-reason";
    const block = el("button", "btn", "Block");
    block.dataset.action = "block";
    block.addEventListener("click", async () => {
      const text = reason.value.trim();
      if (!text) return toast("A block reason is required.", "error");
      await run(() => uiTransition(plan, "block", text));
    });
    blockBox.append(reason, block);
  }
}

// Every UI action is recorded as a /plan command with actor "andy", so the browser and the
// hook feed write the same history vocabulary and the same state-machine rules apply.
async function uiTransition(plan, command, note) {
  return api(`/plans/${plan.id}/commands`, {
    method: "POST",
    body: JSON.stringify({ command, note: note || "", by: "andy" }),
  });
}

async function performAction(plan, action) {
  let note = null;
  if (action.needsNote) {
    const labels = { fail: "What failed (verification findings)?", sendback: "Concerns to address:", defer: "Why defer?", abandon: "Why abandon?" };
    note = prompt(labels[action.id] || "Note:");
    if (note === null) return;
    if (action.id === "fail" && !note.trim()) return toast("A failure reason is required.", "error");
  }
  await run(async () => {
    const result = await uiTransition(plan, action.id, note);
    if (result && result.warnings && result.warnings.length) {
      const box = $("#d-warnings");
      box.innerHTML = "";
      box.append(el("strong", "", "Warnings"));
      for (const w of result.warnings) box.append(el("div", "", w));
      box.classList.remove("hidden");
    }
    return result;
  });
}

async function run(fn) {
  try {
    const result = await fn();
    toast("Done.", "ok");
    await refreshPlan(state.selected);
    renderTable();
    scheduleBoardRefresh();
    await openPlan(state.selected, { keepTab: true, quiet: true });
    return result;
  } catch (e) {
    const box = $("#d-warnings");
    box.innerHTML = "";
    box.append(el("strong", "", e.status === 422 ? "Refused" : "Error"));
    box.append(el("div", "", e.message));
    if (e.body && e.body.warnings) for (const w of e.body.warnings) box.append(el("div", "", w));
    box.classList.remove("hidden");
    toast(e.message, "error");
    return null;
  }
}

function renderHistoryRows(box, history) {
  if (!history.length) { box.append(el("p", "muted", "No transitions yet.")); return; }
  for (const h of [...history].reverse()) {
    const row = el("div", "hrow");
    const move = el("div", "move");
    move.textContent = `${h.fromStatus ?? "—"} → ${h.toStatus}`;
    row.append(move);
    const meta = el("div", "muted");
    meta.textContent = [clock(h.at), h.actorType, h.actorSessionId,
      h.actorHarness ? `harness ${h.actorHarness}` : null, h.command,
      h.gitHead ? h.gitHead.slice(0, 8) : null]
      .filter(Boolean).join(" · ");
    row.append(meta);
    if (h.note) row.append(el("div", "", h.note));
    if (h.separationOfDutiesWarning) row.append(el("div", "sod", "⚠ separation of duties: implemented and verified by the same session"));
    box.append(row);
  }
}

function renderHistory(history) {
  const box = $("#d-history");
  box.innerHTML = "";
  renderHistoryRows(box, history);
}

const EVIDENCE_STATUSES = ["implemented", "verifying", "verified", "done"];

// R2 completion evidence: linked write-ups (title/body/How to view + video/summary links),
// checked-steps summary, and the status-history timeline. Non-terminal plans say so instead.
function renderEvidence(plan, detail) {
  const box = $("#d-evidence");
  box.innerHTML = "";
  if (!EVIDENCE_STATUSES.includes(plan.status)) {
    box.append(el("p", "muted", "Not finished yet — evidence appears when the plan is implemented or finished."));
    return;
  }
  const writeups = (detail && detail.writeups) || [];
  box.append(el("h3", "", "Completion evidence"));
  const wbox = el("div", "evidence-writeups");
  if (!writeups.length) {
    wbox.append(el("p", "muted", "No linked write-up yet. Published write-ups live under What's new."));
  }
  for (const w of writeups) {
    const item = el("div", "evidence-item");
    item.append(el("div", "evidence-title", w.title || "Feature write-up"));
    if (w.body) item.append(el("p", "evidence-body", w.body));
    if (w.howToView) item.append(el("div", "evidence-howto", `How to view: ${w.howToView}`));
    const links = el("div", "evidence-links");
    const addLink = (href, text, external = false) => {
      const link = document.createElement("a");
      link.href = href;
      link.textContent = text;
      if (external) { link.target = "_blank"; link.rel = "noopener"; }
      links.append(link);
    };
    if (w.videoUrl || w.id) addLink(w.videoUrl || `/feature-videos/${encodeURIComponent(w.id)}`, "Watch video", true);
    if (w.id) addLink(`/summary/${encodeURIComponent(w.id)}`, "Open write-up");
    addLink("/summary", "What's new");
    item.append(links);
    wbox.append(item);
  }
  box.append(wbox);
  const progress = (detail && detail.progress) || plan.progress || {};
  const total = progress.total ?? 0;
  const checked = progress.checkedCount ?? 0;
  box.append(el("div", "evidence-steps", total ? `Steps: ${checked} of ${total} checked` : "Steps: none recorded"));
  const timeline = el("div", "evidence-timeline");
  timeline.append(el("div", "evidence-section-title", "Status timeline"));
  renderHistoryRows(timeline, (detail && detail.history) || []);
  box.append(timeline);
}

function relationList(links) {
  const ul = el("ul", "deps");
  if (!links || !links.length) { ul.append(el("li", "muted", "none")); return ul; }
  for (const d of links) {
    const li = el("li");
    li.append(el("span", "badge", d.status), document.createTextNode(` ${d.slug}`));
    li.style.cursor = "pointer";
    li.addEventListener("click", () => { const plan = state.plans.get(d.id); if (plan) openPlan(d.id); });
    ul.append(li);
  }
  return ul;
}

function renderDeps(deps, detail) {
  const box = $("#d-deps");
  box.innerHTML = "";
  if (!deps.length) { box.append(el("li", "muted", "none")); return; }
  for (const d of deps) {
    const li = el("li");
    li.append(el("span", "badge", d.status), document.createTextNode(` ${d.slug}`));
    li.style.cursor = "pointer";
    li.addEventListener("click", () => { const plan = state.plans.get(d.id); if (plan) openPlan(d.id); });
    box.append(li);
  }
}

/// Structured report relationships other than dependsOn (which keeps its own section):
/// unblocks (inverse of dependsOn), supersedes and supersededBy. Same list/badge contract
/// as Dependencies, plain rows in the existing side-panel design language.
function renderRelations(detail, plan) {
  const box = $("#d-relations");
  if (!box) return;
  box.innerHTML = "";
  const pick = (key) => {
    const fromDetail = detail && detail[key];
    if (Array.isArray(fromDetail) && fromDetail.length) return fromDetail;
    const fromPlan = plan && plan[key];
    return Array.isArray(fromPlan) ? fromPlan : [];
  };
  const groups = [
    ["Unblocks", pick("unblocks")],
    ["Supersedes", pick("supersedes")],
    ["Superseded by", pick("supersededBy")],
  ];
  for (const [label, links] of groups) {
    const group = el("div", "relation-group");
    group.append(el("div", "relation-label", label));
    group.append(relationList(links));
    box.append(group);
  }
}

/// Report metadata on the plan record (plan-report-metadata): author-written summary,
/// user impact and origin, waitingOn, and the done-state facts. Read-only here; edits go
/// through the metadata/status tools. Facts render only when present (never inferred).
function renderReportMetadata(plan, detail) {
  const box = $("#d-report");
  if (!box) return;
  box.innerHTML = "";
  const pick = (key) => (detail && detail[key] !== undefined && detail[key] !== null)
    ? detail[key] : plan[key];
  const add = (label, value) => {
    if (value === undefined || value === null || value === "") return;
    const row = el("div", "fact");
    row.append(el("span", "fact-label", `${label}: `));
    row.append(el("span", "fact-value", String(value)));
    box.append(row);
  };
  add("Summary", pick("summary"));
  add("User impact", pick("userImpact"));
  add("Origin", pick("origin"));
  add("Waiting on", pick("waitingOn"));
  const stamp = (value) => {
    if (value === undefined || value === null || value === "") return null;
    const d = new Date(value);
    return Number.isNaN(d.getTime()) ? String(value) : d.toLocaleString();
  };
  add("Landed", pick("landedSha"));
  add("Deployed", pick("deployedSha"));
  add("Deploy run", pick("deployRunId"));
  add("Verified by", pick("verifiedBy"));
  add("Verified at", stamp(pick("verifiedAt")));
  add("Done at", stamp(pick("doneAt")));
  if (!box.children.length) box.append(el("p", "muted", "No report metadata yet."));
}

// ---------- dialogs (submit / repositories) ----------

function openSubmit() {
  if (!state.repos.length) { toast("Register a repository first.", "error"); $("#repos-dialog").showModal(); return; }
  $("#s-warnings").classList.add("hidden");
  $("#submit-dialog").showModal();
}

async function submitPlan(event) {
  event.preventDefault();
  const repo = $("#s-repo").value;
  const name = $("#s-name").value.trim();
  const description = $("#s-description") ? $("#s-description").value.trim() : "";
  const markdown = $("#s-markdown").value;
  try {
    const result = await api("/plans", { method: "POST", body: JSON.stringify({ repo, name, description, markdown }) });
    if (result.warnings && result.warnings.length) {
      const box = $("#s-warnings");
      box.innerHTML = "";
      for (const w of result.warnings) box.append(el("div", "", w));
      box.classList.remove("hidden");
    }
    $("#submit-dialog").close();
    $("#s-name").value = "";
    if ($("#s-description")) $("#s-description").value = "";
    if (result.routed) {
      // Spoke-owned repository: the spoke writes and registers the file; it shows up on
      // the board after the next projection refresh.
      toast(`Queued for spoke ${result.workerId || ""} — the plan appears after it registers`, "ok");
      await loadPlans();
      return;
    }
    toast(`Submitted ${result.slug}`, "ok");
    await loadPlans();
    void openPlan(result.id);
  } catch (e) {
    toast(e.message, "error");
  }
}

async function registerRepo(event) {
  event.preventDefault();
  const rootPath = $("#r-path").value.trim();
  if (!rootPath) return;
  try {
    await api("/repositories", {
      method: "POST",
      body: JSON.stringify({ rootPath, isDefault: $("#r-default").checked }),
    });
    $("#r-path").value = "";
    await loadRepos();
    toast("Repository registered.", "ok");
  } catch (e) {
    toast(e.message, "error");
  }
}

// ---------- spokes (part 3: presence + the pairing approval) ----------

async function loadSpokes() {
  const res = await api("/workers");
  state.workers = res.workers || [];
  // The lens (part 4): each spoke's plan projections ride /overview — show them under
  // the presence row so a spoke's work is visible from the hub's dashboard.
  let byWorker = new Map();
  for (let attempt = 0; attempt < 2 && byWorker.size === 0; attempt++) {
    try {
      const overview = await api("/overview");
      for (const s of overview.spokes || []) byWorker.set(s.workerId, s);
    } catch { /* presence still renders without the lens */ }
    if (byWorker.size === 0 && attempt === 0) await new Promise((r) => setTimeout(r, 800));
  }
  const list = state.workers;
  const withPlans = [...byWorker.values()].filter((s) => (s.plans || []).length).length;
  const badge = $("#spokes-count");
  if (badge) {
    badge.textContent = String(withPlans);
    badge.classList.toggle("hidden", withPlans === 0);
  }
  $("#spokes-list").innerHTML = list.length
    ? list.map((w) => {
        const spoke = byWorker.get(w.id);
        const plans = (spoke && spoke.plans) || [];
        const visible = plans.slice(0, 25);
        const planList = plans.length
          ? `<ul class="repos spoke-plans">${visible.map((p) => `<li>
                <span class="st ${p.blocked ? "offline" : "online"}">${escapeHtml(STATUS_LABEL[p.status] || p.status)}</span>
                <span class="name">${escapeHtml(p.title || p.name)}</span>
                <span class="muted">${escapeHtml(p.repository || "")} · ${p.progress ? `${p.progress.checkedCount}/${p.progress.total}` : ""}</span>
              </li>`).join("")}${plans.length > visible.length
                ? `<li class="muted">…and ${plans.length - visible.length} more (use the board's search and filters)</li>`
                : ""}</ul>`
          : `<span class="muted">no plans projected</span>`;
        const total = plans.length;
        const counts = {};
        for (const p of plans) counts[p.status] = (counts[p.status] || 0) + 1;
        const countText = total
          ? `${total} plan${total === 1 ? "" : "s"} — ${Object.entries(counts).map(([k, v]) => `${v} ${STATUS_LABEL[k] || k}`).join(", ")}`
          : "no plans projected";
        return `<li title="${escapeHtml(w.id)}">
        <span class="st ${w.online ? "online" : "offline"}">${w.online ? "online" : "offline"}</span>
        <span class="name">${escapeHtml(w.name || "(unregistered)")} · ${escapeHtml(w.machine || "?")} · v${escapeHtml(w.version || "?")}</span>
        <span class="muted spoke-count-text">${escapeHtml(countText)}</span>
        <span class="muted">${escapeHtml((w.capabilities || []).map((c) => c.kind).join(", ") || "no capabilities")}</span>
        <span class="muted">${escapeHtml((w.repositories || []).join(", "))}</span>
        ${planList}
      </li>`;
      }).join("")
    : `<li class="muted">no spokes paired yet — create a pairing code below</li>`;
}

// The pairing flow (rule 10): create a nonce here, the spoke's operator enters it on the
// spoke side, this browser approves with the admin session, the spoke's poll receives the
// token once. The contract header rides along like every /workers/ call.
const contractHeaders = () => ({ "X-AgentHQ-Contract": "1" });

async function createPairing() {
  try {
    const nonce = await api("/workers/pairing", { method: "POST", headers: contractHeaders() });
    state.pairingNonce = nonce.nonce;
    $("#pairing-hint").textContent =
      `Code ${nonce.nonce} — valid until ${new Date(nonce.expiresAt).toLocaleTimeString()}. Enter it on the spoke, then press Approve.`;
    await loadSpokes();
  } catch (e) {
    toast(e.message, "error");
  }
}

async function approvePairing(event) {
  event.preventDefault();
  const name = $("#spoke-name").value.trim();
  const nonce = state.pairingNonce;
  if (!name || !nonce) return toast("Create a pairing code first and enter the spoke name.", "error");
  try {
    await api(`/workers/pairing/${encodeURIComponent(nonce)}/approve`, {
      method: "POST",
      headers: contractHeaders(),
      body: JSON.stringify({ name }),
    });
    state.pairingNonce = null;
    $("#pairing-hint").textContent = "";
    $("#spoke-name").value = "";
    toast("Spoke paired.", "ok");
    await loadSpokes();
  } catch (e) {
    toast(e.message, "error");
  }
}

$("#btn-spokes").addEventListener("click", () => { void loadSpokes(); $("#spokes-dialog").showModal(); });
$("#btn-cancel-spokes").addEventListener("click", () => $("#spokes-dialog").close());
$("#btn-create-pairing").addEventListener("click", createPairing);
$("#spokes-form").addEventListener("submit", approvePairing);

// ---------- wiring ----------

// A session's plan link opens the plan it is working (joined on the plan's session id).
$("#sessions").addEventListener("click", (e) => {
  const a = e.target.closest(".session-plan");
  if (!a) return;
  e.preventDefault();
  const plan = [...state.plans.values()].find((p) => p.slug === a.dataset.slug);
  if (plan) openPlan(plan.id);
});

$("#btn-view-table").addEventListener("click", () => setView("table"));
$("#btn-view-board").addEventListener("click", () => setView("board"));

$("#filters").addEventListener("click", async (e) => {
  const chip = e.target.closest(".chip");
  if (!chip || chip.dataset.view === undefined && !chip.dataset.filter) return;
  // Chips toggle: pressing the active one again returns to the unfiltered table.
  state.filter = chip.classList.contains("active") ? "all" : chip.dataset.filter;
  for (const c of document.querySelectorAll(".chip")) c.classList.toggle("active", c === chip);
  // ready/blocked/now are server-side queries; re-ask so the chip always shows the live answer.
  if (["ready", "blocked", "__now"].includes(state.filter)) {
    try { await loadPlans(); return; } catch { /* fall back to the cached sets */ }
  }
  renderTable();
});
$("#repo-filter").addEventListener("change", async (e) => {
  state.repoFilter = e.target.value;
  state.plans.clear();
  await loadPlans();
});
$("#search").addEventListener("input", (e) => { state.search = e.target.value; renderTable(); });
$("#status-filter-btn").addEventListener("click", () => toggleStatusMenu());
$("#status-filter-menu").addEventListener("change", (e) => {
  const cb = e.target.closest("input[data-status-option]");
  if (!cb) return;
  const next = new Set(state.statusFilter);
  if (cb.checked) next.add(cb.value);
  else next.delete(cb.value);
  setStatusFilter([...next]);
});
$("#status-filter-menu").addEventListener("click", (e) => {
  const preset = e.target.closest("[data-status-preset]");
  if (!preset) return;
  if (preset.dataset.statusPreset === "all") setStatusFilter([]);
  else setStatusFilter(activeStatusSelection(allFilterStatuses()));
});
document.addEventListener("click", (e) => {
  const root = $("#filter-status");
  if (!root || root.contains(e.target)) return;
  toggleStatusMenu(false);
});

// Header click toggles direction on the current key and starts descending on a new one.
for (const th of document.querySelectorAll("#plans-table thead th[data-sort]")) {
  th.addEventListener("click", () => {
    const key = th.dataset.sort;
    if (state.sort === key) state.dir = state.dir === "asc" ? "desc" : "asc";
    else { state.sort = key; state.dir = key === "name" || key === "session" ? "asc" : "desc"; }
    renderTable();
  });
}

$("#btn-close-drawer").addEventListener("click", closeDrawer);
for (const tab of document.querySelectorAll(".tab")) {
  tab.addEventListener("click", () => {
    state.tab = tab.dataset.tab;
    if (state.selected) showTab(state.selected, state.tab);
    else showTab(null, state.tab);
  });
}
$("#priority-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const plan = state.plans.get(state.selected);
  if (!plan) return;
  const priority = Number($("#d-priority").value) || 0;
  await run(() => api(`/plans/${plan.id}`, { method: "PATCH", body: JSON.stringify({ priority }) }));
});
$("#btn-submit").addEventListener("click", openSubmit);
$("#submit-form").addEventListener("submit", submitPlan);
$("#repo-form").addEventListener("submit", registerRepo);
$("#btn-repos").addEventListener("click", () => $("#repos-dialog").showModal());
$("#btn-cancel-submit").addEventListener("click", () => $("#submit-dialog").close());
$("#btn-cancel-repo").addEventListener("click", () => $("#repos-dialog").close());
$("#btn-clear").addEventListener("click", () => { $("#activity-list").innerHTML = ""; setUnread(0); renderActivityBreakdown(); });
$("#btn-activity").addEventListener("click", () => toggleActivity());
$("#show-build-activity").addEventListener("change", async (e) => {
  state.showBuildActivity = e.target.checked;
  if (state.showBuildActivity) {
    // Reveal: refill the recent tail from /events (the hidden rows were never in the DOM).
    await backfillActivity();
  } else {
    for (const li of [...$("#activity-list").children]) if (li.dataset.kind === "build") li.remove();
  }
  renderActivityBreakdown();
});
$("#btn-build-problems-all").addEventListener("click", () => {
  state.problemShowAll = !state.problemShowAll;
  if (state.build) renderBuild(state.build);
});
$("#btn-build").addEventListener("click", () => {
  const panel = $("#build-panel");
  const collapsed = !panel.classList.contains("collapsed");
  setBuildCollapsed(collapsed);
  if (!collapsed) panel.scrollIntoView({ behavior: "smooth", block: "nearest" });
});
$("#btn-close-activity").addEventListener("click", () => setActivity(false));
$("#scrim").addEventListener("click", () => {
  // Same dismissal as the X buttons: background click closes the front-most layer.
  if (!isClosed($("#drawer"))) closeDrawer();
  else if (!isClosed($("#activity-panel"))) setActivity(false);
});
document.addEventListener("keydown", (e) => {
  if (e.key !== "Escape") return;
  const menu = $("#status-filter-menu");
  if (menu && !menu.classList.contains("hidden")) {
    toggleStatusMenu(false);
    $("#status-filter-btn")?.focus();
    return;
  }
  if (!isClosed($("#drawer"))) closeDrawer();
  else if (!isClosed($("#activity-panel"))) setActivity(false);
});
// While a panel is open, a press anywhere outside it dismisses it. This is a dismissal press,
// so it is consumed (capture phase, default prevented): on a narrow screen the fly-out covers
// the table, and without this the press would also open the row underneath.
// Elements layered above the panels (dialogs, toast) are not "outside".
document.addEventListener("pointerdown", (e) => {
  const t = e.target;
  if (!(t instanceof Element)) return;
  if (t.closest("dialog, .toast, .drawer, .activity-panel, #topbar")) return;
  const open = !isClosed($("#drawer")) || !isClosed($("#activity-panel"));
  if (!open) return;
  e.preventDefault();
  e.stopPropagation();
  if (!isClosed($("#drawer"))) closeDrawer();
  else setActivity(false);
}, true);
setInterval(() => {
  renderTable();
  renderSessions();
  if (state.view === "board") renderBoard();
}, 30_000);

// Panels start below the topbar; when the bar wraps (narrow screens) they follow its height.
function syncTopbarHeight() {
  const bar = $("#topbar");
  const h = bar.getBoundingClientRect().height;
  if (h === 0) return;
  document.documentElement.style.setProperty("--topbar-h", `${Math.round(h)}px`);
  document.body.style.gridTemplateRows = `${Math.round(h)}px minmax(0, 1fr)`;
}
new ResizeObserver(syncTopbarHeight).observe($("#topbar"));

(async function init() {
  syncTopbarHeight();
  restoreBuildPanel();
  restoreStatusFilter();
  updateStatusFilterButton();
  await loadHealth();
  await loadRepos();
  await loadPlans();
  await loadSessions();
  await loadBuild();
  setInterval(loadBuild, 15_000);
  // Start from the server's current position; history before load is not shown as live tail.
  // The unknown-type watcher starts one step back so an extension event recorded just before
  // the page opened still surfaces.
  try {
    const boom = await api("/events?sinceSeq=0");
    state.lastSeq = boom.lastSeq;
    maxSeenSeq = Math.max(0, boom.lastSeq - 50);
    $("#conn-seq").textContent = `seq ${state.lastSeq}`;
  } catch { /* stream will catch up */ }
  connectStream();
  setInterval(loadHealth, 30_000);
  // Reload-proof activity: backfill the recent tail so the panel survives a reload.
  void backfillActivity();
  // Quiet-vs-stalled: show the age of the last event next to the sequence number.
  let lastEventAt = Date.now();
  const bumpAge = () => { lastEventAt = Date.now(); };
  setInterval(() => {
    const age = Math.round((Date.now() - lastEventAt) / 1000);
    const el = $("#conn-seq");
    if (el) el.textContent = `seq ${state.lastSeq} · quiet ${age < 90 ? `${age}s` : `${Math.round(age / 60)}m`}`;
  }, 15_000);
})();
