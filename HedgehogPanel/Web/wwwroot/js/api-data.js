/* Generated from JSX via Babel (preset: react); this file is the source of record. */
const NOW = Date.now();
const min = m => new Date(NOW - m * 60_000);
const hr = h => new Date(NOW - h * 60 * 60_000);
const day = d => new Date(NOW - d * 86_400_000);
const SERVICE_TYPES = {
  0: {
    label: "Minecraft",
    icon: "rocket"
  },
  1: {
    label: "Web",
    icon: "globe"
  },
  2: {
    label: "Database",
    icon: "database"
  },
  3: {
    label: "Worker",
    icon: "service"
  },
  4: {
    label: "Custom",
    icon: "terminal"
  }
};
const EVENT_DECORATION = {
  login_success: {
    ico: "log_in",
    tone: "ok"
  },
  login_failed: {
    ico: "lock",
    tone: "danger"
  },
  logout: {
    ico: "log_out",
    tone: "ok"
  },
  service_start: {
    ico: "play",
    tone: "ok"
  },
  service_stop: {
    ico: "stop",
    tone: "warn"
  },
  server_warning: {
    ico: "alert",
    tone: "warn"
  },
  node_offline: {
    ico: "power",
    tone: "danger"
  },
  user_created: {
    ico: "user",
    tone: "ok"
  },
  password_change: {
    ico: "key",
    tone: "ok"
  },
  "User.Login.Success": {
    ico: "log_in",
    tone: "ok"
  },
  "User.Login.Failed": {
    ico: "lock",
    tone: "danger"
  },
  "User.Login.Blocked": {
    ico: "lock",
    tone: "danger"
  },
  "User.Logout": {
    ico: "log_out",
    tone: "ok"
  },
  "User.Created": {
    ico: "user",
    tone: "ok"
  },
  "User.Deleted": {
    ico: "trash",
    tone: "danger"
  },
  "User.Unlocked": {
    ico: "check",
    tone: "ok"
  }
};
const EVENT_LABELS = {
  login_success: "logged in",
  login_failed: "failed login attempt",
  logout: "logged out",
  service_start: "started service",
  service_stop: "stopped service",
  server_warning: "server warning",
  node_offline: "node offline",
  user_created: "created user",
  password_change: "changed password",
  "User.Login.Success": "logged in",
  "User.Login.Failed": "failed login attempt",
  "User.Login.Blocked": "blocked login attempt",
  "User.Logout": "logged out",
  "User.Created": "created user",
  "User.Deleted": "deleted user",
  "User.Unlocked": "unlocked account"
};
const fmtAgo = date => {
  const now = Date.now();
  let d;
  if (typeof date === "number") d = date;else if (typeof date === "string") d = new Date(date).getTime();else if (date instanceof Date) d = date.getTime();else d = now;
  const s = Math.max(1, Math.floor((now - d) / 1000));
  if (s < 60) return s + "s";
  if (s < 3600) return Math.floor(s / 60) + "m";
  if (s < 86400) return Math.floor(s / 3600) + "h";
  return Math.floor(s / 86400) + "d";
};
const fmtAbs = date => {
  const d = date instanceof Date ? date : new Date(date);
  return d.toLocaleString("cs-CZ", {
    dateStyle: "medium",
    timeStyle: "short"
  });
};

/* Map backend ServerStatus enum values to frontend status strings. */
const SERVER_STATUS_MAP = {
  online: "running",
  offline: "stopped",
  maintenance: "warning",
  unknown: "stopped"
};

/* Live globals — start empty, populated by __hh_load_data() before first render. */
let USERS = [];
let GROUPS = [];
let SERVERS = [];
let NODES = [];
let SERVICES = [];
let EVENTS = [];
let PERMISSIONS = [];
let PERMISSION_GRANTS = {};
let CURRENT_USER = null;

/* Read the readable CSRF cookie the backend issues to every visitor. */
window.__hh_csrf = () =>
  (document.cookie.split("; ").find(r => r.startsWith("XSRF-TOKEN=")) || "=").split("=").slice(1).join("=");

/* fetch() wrapper that always carries credentials + the CSRF token (JSON body by default).
   Once the session is over it opens the sign-in page instead of answering. */
window.__hh_api = async (url, opts = {}) => {
  const headers = Object.assign({ "X-CSRF-Token": window.__hh_csrf() }, opts.headers || {});
  if (opts.body != null && !headers["Content-Type"]) headers["Content-Type"] = "application/json";
  const res = await fetch(url, Object.assign({ credentials: "same-origin" }, opts, { headers }));
  /* A change gets 400 then, not 401: the CSRF token, which belonged to the session, is checked
     first. Other mistakes give 400 too, so ask who is signed in. */
  const check = res.status === 400 ? await fetch("/api/me", { credentials: "same-origin" }).catch(() => res) : res;
  if (check.status !== 401) return res;
  window.__hh_to_login(true);
  /* Never settles: the page is about to go, so nobody has to handle this answer. */
  return new Promise(() => {});
};

/* The API answers 401 once the session is over; only signing in again helps then. The sign-in
   page says so when the session ended by itself. */
window.__hh_to_login = ended => {
  window.location.href = "/html/login.html" + (ended ? "?ended" : "");
};

/* Load groups (admin only) together with their members from the backend. */
window.__hh_loadGroups = async () => {
  const res = await window.__hh_api("/api/admin/groups").catch(() => null);
  if (!res || !res.ok) return [];
  const raw = await res.json();
  return Promise.all(raw.map(async g => {
    let members = [];
    const mr = await window.__hh_api(`/api/admin/groups/${encodeURIComponent(g.name)}/members`).catch(() => null);
    if (mr && mr.ok) {
      const rawMembers = await mr.json();
      members = rawMembers.map(m => ({
        userId: m.userId,
        username: m.username,
        email: m.email || "",
        priority: m.priority
      }));
    }
    return {
      uuid: g.id,
      name: g.name,
      description: g.description || "",
      priority: 0,
      members
    };
  }));
};

/* Fetch all panel data from the Hedgehog Panel backend API. */
window.__hh_load_data = async () => {
  const csrfToken = (document.cookie.split("; ").find(r => r.startsWith("XSRF-TOKEN=")) || "=").split("=").slice(1).join("=");
  const hdrs = {
    "X-CSRF-Token": csrfToken
  };
  const get = url => fetch(url, {
    credentials: "same-origin",
    headers: hdrs
  });
  const [meR, srvR, nodeR] = await Promise.allSettled([get("/api/me"), get("/api/servers"), get("/api/nodes")]);

  /* /api/me — current user identity */
  if (meR.status === "fulfilled" && meR.value.status === 401) {
    window.__hh_to_login(true);
    /* Never settles: the page is about to go, so nothing should be drawn without a user. */
    return new Promise(() => {});
  }
  if (meR.status === "fulfilled" && meR.value.ok) {
    CURRENT_USER = await meR.value.json();
  }

  /* /api/admin/users (admin only; the API refuses anyone else) */
  const usrR = CURRENT_USER && CURRENT_USER.isAdmin ? await get("/api/admin/users").catch(() => null) : null;
  if (usrR && usrR.ok) {
    const raw = await usrR.json();
    USERS = raw.map(u => ({
      uuid: u.guid,
      username: u.username,
      email: u.email || "",
      firstname: u.firstName || "",
      middlename: u.middleName || "",
      lastname: u.lastName || "",
      isAdmin: u.isAdmin,
      twoFactor: u.twoFactor,
      group: u.highestPriorityGroup || null,
      createdAt: new Date()
    }));
  } else if (CURRENT_USER) {
    /* Non-admin: synthesize a single entry from /api/me */
    const parts = (CURRENT_USER.displayName || CURRENT_USER.username).split(" ");
    USERS = [{
      uuid: "current",
      username: CURRENT_USER.username,
      email: "",
      firstname: parts[0] || CURRENT_USER.username,
      middlename: "",
      lastname: parts.slice(1).join(" ") || "",
      isAdmin: CURRENT_USER.isAdmin,
      group: CURRENT_USER.isAdmin ? "admin" : "default",
      createdAt: new Date()
    }];
  }

  /* /api/admin/groups (admin only) */
  if (CURRENT_USER && CURRENT_USER.isAdmin) {
    GROUPS = await window.__hh_loadGroups();
  }

  /* /api/servers */
  if (srvR.status === "fulfilled" && srvR.value.ok) {
    const raw = await srvR.value.json();
    SERVERS = raw.map(s => {
      const rawStatus = (s.status || "unknown").toLowerCase();
      const status = SERVER_STATUS_MAP[rawStatus] || rawStatus;
      return {
        uuid: s.id,
        name: s.name,
        kind: "dedicated",
        parent: null,
        ip: "—",
        daemon_port: 0,
        node_uuid: s.nodeUuid || null,
        role: (s.role || "viewer").toLowerCase(),
        owner: s.owner || "—",
        status,
        cpu: 0,
        ram: 0,
        disk: 0,
        uptime: "—",
        description: s.description || "",
        /* short address in this user's list: number (1-254) and DNS-style label */
        localId: s.localId != null ? s.localId : null,
        localDn: s.localDn || null,
        address: s.address || null,
        dnsAddress: s.dnsAddress || null
      };
    });
  }

  /* /api/nodes */
  if (nodeR.status === "fulfilled" && nodeR.value.ok) {
    const raw = await nodeR.value.json();
    NODES = raw.map(n => ({
      uuid: n.id,
      name: n.name,
      ip: n.ipAddress || "—",
      port: n.port || 0,
      status: (n.status != null ? String(n.status) : "unknown").toLowerCase(),
      /* null until a daemon has answered; showing "now" for a node never seen would be a lie */
      lastSeen: n.lastSeen ? new Date(n.lastSeen).getTime() : null,
      description: n.description || "",
      version: n.daemonVersion || null,
      paired: !!n.paired,
      daemonUuid: n.daemonUuid || null,
      protocolVersion: n.protocolVersion || null,
      compatibility: n.compatibility || null,
      lastError: n.lastError || null,
      /* SHA256:… of the daemon's pinned TLS key; null until one is pinned */
      keyFingerprint: n.keyFingerprint || null
    }));
  }

  /* Publish all globals to the window so components can read them. */
  Object.assign(window, {
    USERS,
    GROUPS,
    NODES,
    SERVERS,
    SERVICES,
    EVENTS,
    SERVICE_TYPES,
    EVENT_DECORATION,
    EVENT_LABELS,
    PERMISSIONS,
    PERMISSION_GRANTS,
    CURRENT_USER,
    fmtAgo,
    fmtAbs,
    NOW,
    min,
    hr,
    day
  });
};

/* Publish statics immediately; dynamic data follows after __hh_load_data(). */
Object.assign(window, {
  USERS,
  GROUPS,
  NODES,
  SERVERS,
  SERVICES,
  EVENTS,
  SERVICE_TYPES,
  EVENT_DECORATION,
  EVENT_LABELS,
  PERMISSIONS,
  PERMISSION_GRANTS,
  CURRENT_USER,
  fmtAgo,
  fmtAbs,
  NOW,
  min,
  hr,
  day
});