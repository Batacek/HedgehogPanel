# 🦔 Hedgehog Panel

[![License: Apache](https://img.shields.io/badge/License-Apache%202.0-yellow.svg)](https://opensource.org/licenses/Apache-2-0)
![C#](https://img.shields.io/badge/C%23-239120?logo=c-sharp&logoColor=white)
![.NET](https://img.shields.io/badge/.NET-10-blue)
![PostgreSQL](https://img.shields.io/badge/PostgreSQL-316192?logo=postgresql&logoColor=white)
 ![HTML5](https://img.shields.io/badge/HTML5-E34F26?logo=html5&logoColor=white) ![CSS3](https://img.shields.io/badge/CSS3-1572B6?logo=css3&logoColor=white) ![JavaScript](https://img.shields.io/badge/JavaScript-F7DF1E?logo=javascript&logoColor=black)

Hedgehog Panel is a personal project that is being built to gain experience and to create a C# alternative to existing server management panels like Pterodactyl or Portainer.

---
## Overview
Hedgehog Panel consists of two main components:

- **Backend (C#)** — Handles API requests, user management, and service configuration.
- **Daemon (Rust)** — A lightweight and secure background service responsible for directly controlling server processes and services. It lives in its own repository, [HedgehogDaemon](https://github.com/Batacek/HedgehogDaemon), and runs on every machine the panel manages. One machine with a daemon is a **node** in the panel.

## Technologies

| Component | Language / Framework |
|-----------|----------------------|
| Backend   | C# (.NET 10)         |
| Daemon    | Rust                 |
| Frontend  | HTML/CSS/JS          |
| Database  | PostgreSQL           |

---
## Running with Docker

`compose.yaml` runs the panel and PostgreSQL. The panel listens on `127.0.0.1` only, for a reverse proxy on the same machine.

1. `cp .env.example .env` and fill it in: passwords (for example `openssl rand -base64 32`) and `ALLOWED_HOSTS`, the host name people will use.
2. `docker compose up -d --build`. The `migrate` service brings the database schema up to date first, then the panel starts.
3. Open the panel through your reverse proxy and create the first administrator. If the setup asks for a code: `docker compose exec panel cat data/setup-code`, or look for "setup code" in `docker compose logs panel`.

Back up the `db-data` and `panel-data` volumes together. `panel-data` holds the panel's identity, which paired daemons recognise it by, the key that decrypts the daemon tokens and the secrets for [two-factor authentication](#two-factor-authentication), and the password pepper when it is on. Without that key nobody can sign in with a code from their app. `panel-keys` holds the keys that protect sessions, so nobody is signed out when the container is replaced. Leave it out of backups: anyone who has those keys can forge a session, and losing them only signs everyone out.

`HedgehogPanel/.env.example` is for running the panel without Docker (`dotnet run`).

### Running behind a reverse proxy

The proxy terminates TLS and passes the client's address and scheme on. For nginx:

```nginx
location / {
    proxy_pass http://127.0.0.1:5050;
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
}
```

The panel believes those headers only from proxies it trusts. Without that, every client shares the proxy's address: one client can use up the login limit for everyone, and the audit log records the proxy. The panel also cannot tell that the request was HTTPS, so it sends no HSTS and nobody can sign in (see [Passwords only over HTTPS](#passwords-only-over-https)).

| Setting | Default | Meaning |
| --- | --- | --- |
| `Security__TrustedProxies` | empty | Proxy addresses or CIDR networks, separated by semicolons. Empty trusts only a proxy on the same machine talking over loopback |
| `Security__Https__Hsts` | `true` | Send `Strict-Transport-Security` on HTTPS responses (not in Development, never for localhost) |
| `Security__Https__HstsMaxAgeDays` | `365` | How long browsers remember to use only HTTPS |
| `Security__Https__RedirectToHttps` | `false` | Redirect plain HTTP to HTTPS on port 443. Usually the proxy does this |
| `Security__Https__RequireHttps` | `true` | Refuse sign-in, the first-run setup and everything else that takes a password over plain HTTP, except on `localhost` (not in Development) |

With `compose.yaml`, a proxy on the host reaches the panel from the gateway of the containers' network, so `TRUSTED_PROXIES` is that gateway (`172.30.120.1`, matching `PANEL_SUBNET`). That is safe because the port is published on `127.0.0.1` only. If you publish it on all interfaces, do not trust the gateway: every connection would come from it.

### Passwords only over HTTPS

Outside Development, the panel does not take passwords over plain HTTP, where anyone on the way could read them. It answers `403` with the title *HTTPS required* instead of the sign-in and setup pages, and `403` with `"httpsRequired": true` to the requests that sign in, set the panel up, create a user, or change a password or two-factor authentication. Everything else, including sessions that already exist, goes on working.

If people see this page although their address starts with `https://`, the panel does not learn about the HTTPS from the proxy. The panel's log says which host was asked for, the address the request came from, and which of these it is:

- **The proxy sends no `X-Forwarded-Proto`.** Caddy, Traefik and Cloudflare Tunnel send it on their own. nginx needs the `proxy_set_header` line above, Apache `RequestHeader set X-Forwarded-Proto "https"`, HAProxy `http-request set-header X-Forwarded-Proto https`.
- **The panel does not trust the proxy.** Add the address from the log to `Security__TrustedProxies`, if it is the proxy's. This is needed whenever the proxy does not connect over loopback, for example from another container.
- **The proxy says `http`,** because something in front of it, such as a tunnel or a load balancer, takes the HTTPS connections. The proxy then has to pass on the header it got: in nginx `$http_x_forwarded_proto` instead of `$scheme`, as long as only that other proxy can reach nginx.

The panel's own machine is an exception: `localhost`, `127.0.0.0/8` and `[::1]` in the address work over plain HTTP, for example `http://localhost:5050` on the machine itself or through an SSH tunnel to it. What counts is the `Host` header, so a proxy that replaces it with `127.0.0.1` or `localhost`, as nginx does without `proxy_set_header Host`, gets this exception for everybody who comes through it. Only an `X-Forwarded-Proto: http` from a trusted proxy takes it away again.

`Security__Https__RequireHttps=false` turns the check off, for example while a proxy that serves the panel over HTTPS cannot be changed. With `compose.yaml`, add it to the `environment` of the `panel` service. It does not make plain HTTP work in browsers: they keep the panel's cookies only over HTTPS and on `localhost`, and nobody can sign in without them.

### Database

On a new database, `compose.yaml` creates two roles: `DB_ADMIN_USER`, the superuser, for administration only, and `DB_USER`, which the panel connects as and which can only read and change rows (`deploy/postgres/app-role.sql`).

A database created before this has only one role, the superuser, and the panel keeps using it until you switch:

1. Update and recreate the containers: `docker compose down` and `docker compose up -d --build`. The containers' network now has a fixed subnet, which needs the `down`; the volumes and their data stay.
2. Create the panel's role, as the existing superuser:
   ```sh
   docker compose exec -T db psql -U <current DB_USER> -d <DB_NAME> \
     -v app_user=hedgehog_app -v app_password='<new password>' -f /deploy/app-role.sql
   ```
3. In `.env`, set `DB_ADMIN_USER` and `DB_ADMIN_PASSWORD` to the old `DB_USER` and `DB_PASSWORD`, and `DB_USER` and `DB_PASSWORD` to the new role. Then `docker compose up -d`.

### Schema changes

A new version of the panel may change the database schema. The panel records the schema's version in `schema_migrations` and applies what is missing:

- With `compose.yaml`, the `migrate` service does it as `DB_ADMIN_USER` before the panel starts, because the panel's own role may not change the schema.
- Without Docker, run `dotnet HedgehogPanel.dll migrate` before starting the new version. It connects as `DB_MIGRATION_USER` / `DB_MIGRATION_PASSWORD` when they are set, otherwise as the panel's role.
- A panel whose role may change the schema, such as a database that still has only the superuser, applies the changes itself at startup. Otherwise it refuses to start and says to run the migration.

Group names are unique in databases created from the current `create.sql`; the panel checks it either way. To add the constraint to an older database, once it has no duplicate names: `ALTER TABLE groups ADD CONSTRAINT groups_name_key UNIQUE (name);`

Version 7 of the schema limits the length of names, e-mails, descriptions and node addresses to what the panel accepts. It changes no data: a column that already holds longer text gets no limit, and the migration says which one (`docker compose logs migrate`, or the panel's log). The panel checks new text either way. To add a limit later, once the text is shorter, for example: `ALTER TABLE users ADD CONSTRAINT users_firstname_length_check CHECK (char_length(firstname) <= 100);`

For a database on another machine, require TLS:

| Setting | Default | Meaning |
| --- | --- | --- |
| `DB_SSL_MODE` | empty (Npgsql's `Prefer`) | `Disable`, `Allow`, `Prefer`, `Require`, `VerifyCA` or `VerifyFull`. `Prefer` silently falls back to plain text |
| `DB_ROOT_CERT` | empty | CA certificate (PEM) to verify the server with `VerifyCA` or `VerifyFull` |

The panel warns at startup when the database looks remote and TLS is not required. The connection string is built with Npgsql's builder, so any character is safe in the password.

---
## Production and demo mode

The panel runs in one of two modes, set with `Panel__Mode`:

| Mode | What it means |
| --- | --- |
| `Production` | The default. Accounts that still use a public default password (`admin`/`admin123`, `default_user`/`user123`) are locked at startup; they and their data stay, but nobody can sign in with them. A panel without an administrator who can sign in opens the first-run setup. |
| `Demo` | The default when the panel runs in Development. The panel creates `admin`/`admin123` and `default_user`/`user123` and, on a new database, three sample servers. The sign-in page shows the credentials and the app shows a demo banner. Never make a demo panel reachable by people you do not trust. |

### First-run setup

A production panel without an administrator sends every visitor to `/html/setup.html`, where the first administrator is created.

- **For the first 10 minutes after startup** the setup can be started without a code. The console counts down, and the setup page shows how long is left.
- **After that, or always with `Setup__RequireCode=true`,** it needs the setup code. The code is printed to the console and written to `data/setup-code`, readable only by the panel's account. Five wrong codes replace it with a new one.
- **Whoever starts the setup reserves it.** Another browser cannot start it until the setup is finished or the reservation has been idle for 10 minutes.
- **A restart begins a new setup** with a new code and a new 10-minute window. The console log says who started and who completed the setup.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Panel__Mode` | empty | `Production` or `Demo`. Empty means Demo in Development and Production otherwise |
| `Setup__RequireCode` | `false` | Ask for the setup code from the start, for a panel reachable from the internet before you get to it |
| `Setup__OpenMinutes` | `10` | How long after startup the setup can be started without a code |
| `Setup__ReservationMinutes` | `10` | How long a started setup stays reserved without activity |
| `Setup__CodeFile` | `data/setup-code` | Where the setup code is written |

`create.sql` no longer seeds accounts or servers, only the `admin` and `default` groups.

### Creating users

An administrator creates further accounts under **Administration → Users** (`POST /api/admin/users` with `username`, `email` and `password`, and optionally `firstName`, `middleName`, `lastName` and `group`). With `group`, the new user is a member of that group from the start. The group has to exist, and its name has to be written exactly as it is, apart from white space around it; otherwise nothing is created. Without it the user is in no group. Members of the group `admin`, in whatever letter case it is named, are administrators and can do everything. The audit log records each new account as `User.Created`, with its name and group.

---
## Host names and cross-origin access

The panel answers only to the host names it is told about. Out of the box that is the local machine (`localhost`, `127.0.0.1`, `[::1]`), so a panel reached by any other name, for example through a reverse proxy or over Tailscale, refuses every request with `400 Bad Request` until its name is added.

Set both in the `Security` section of `appsettings.json`, or as environment variables:

| Setting | Default | Meaning |
| --- | --- | --- |
| `Security__AllowedHosts` | `localhost;127.0.0.1;[::1]` | Host names the panel answers to, separated by semicolons, for example `panel.example.com;localhost`. `*` turns the check off and is logged as a warning |
| `Security__Cors__Enabled` | `false` | Lets pages on other origins call the API. The panel's own pages do not need it |
| `Security__Cors__AllowedOrigins__0`, `__1`, … | none | Origins allowed when CORS is enabled, for example `https://tools.example.com` |

The panel's responses, error pages included, tell the browser to run only the panel's own scripts and styles, to keep other sites from framing or embedding the panel, and to switch off features it does not use, such as the camera and location (`Content-Security-Policy`, `Permissions-Policy` and related headers). A reverse proxy does not need to add any of them.

Signing in creates a session cookie that page scripts cannot read. The panel does not hand out bearer tokens. Outside Development every cookie is marked `Secure`, so browsers send it only over HTTPS. Chrome and Firefox make an exception for `localhost`, Safari does not. The session cookie, the one that protects against cross-site request forgery, the one that makes a browser known (see [Failed sign-ins](#failed-sign-ins)) and the one between the two steps of signing in (see [Two-factor authentication](#two-factor-authentication)) are named `__Host-HedgehogAuth`, `__Host-HedgehogCsrf`, `__Host-HedgehogDevice` and `__Host-HedgehogSignIn`; browsers let no other host of the same domain set a cookie with such a name. The first two had other names before, so updating to this version signs everyone out once.

The panel keeps a record of every session in the database (`user_sessions`: whose it is, when it started and was last used, the address and browser it was started from). Signing out ends the session itself, not just the browser's copy of the cookie, so a copy taken before does not work any more. Other sessions of the same user go on. Signing in again in the same browser ends the session it had. If the panel cannot end the session, for example because the database is down, signing out fails with a message instead of pretending that it worked.

Every request checks the session against its record and its account. A session ends at once when its account is deleted or locked, when its password or username changes, when its two-factor authentication is turned on or off, or when it joins or leaves the `admin` group, so someone made an administrator signs in again to get the role. Changing or setting a password, and changing who is in the `admin` group, ends the stored sessions in the same step. A session ended for one of these reasons stays ended, even if the account is changed back later. Each ended session is recorded in the audit log as `Session.Revoked` with the reason, once per user, client and minute when an ended cookie is sent again and again. If the database cannot be reached, requests are treated as signed out until it is back, but nobody loses their session.

Updating to the version that added `user_sessions` signs everyone out once, because older cookies belong to no recorded session. After restoring a database backup, empty the table (`TRUNCATE user_sessions`): sessions signed out after the backup was made would otherwise be valid again until their lifetime ends. This signs everyone out. Recovery codes used since then are valid again too, so ask users who used one to make new ones.

A session lasts at most a fixed time from sign-in, 7 days by default, whatever happens in between. On the sign-in page, people can tick **Stay signed in** to keep the session after the browser closes; otherwise it ends with the browser too. An administrator sets this under **Settings → Sign-in sessions** (`GET`/`PUT /api/admin/settings/sessions`):

- the lifetime, from 1 hour to 90 days;
- after how many minutes without activity a session ends (`idleTimeoutMinutes`): from 5 minutes to 24 hours, or 0, the default, for never;
- whether anyone may stay signed in;
- users and groups who may not, whatever the setting for everyone says (`PUT /api/admin/settings/sessions/users/{username}` or `/groups/{name}` with `{ "allowed": false }`).

Signing out after inactivity applies to sessions without **Stay signed in**. Whoever ticked it asked not to be signed out; to include everyone, do not allow staying signed in, for everyone or for some users and groups. Every request with the session counts as activity, and so does opening another page of the panel; reading a page or filling in a form does not. The panel sends no requests by itself, so a forgotten browser does not keep its session. The panel records when a session was last used about once a minute, so a session ends up to a minute after the time set, never before it. Requests while the database cannot be reached do not count, so an outage longer than the time set can sign people out.

Changes apply to existing sessions too: a session older than a shortened lifetime ends, and so does one unused for longer than the time set, and a session that stays signed in for someone who may no longer. Each change is recorded in the audit log. Someone who asks to stay signed in but may not is signed in with a session that ends with the browser. Records of sessions older than the lifetime are deleted every hour.

Calls to `/api/` by someone who is not signed in get `401`, and calls that need more rights get `403`; neither is redirected to the sign-in page. While the database cannot be reached, reading with a session cookie gives `503` instead, because the panel cannot tell whether the session is still valid.

The keys that protect the session cookie and the antiforgery tokens are kept in `Security__DataProtectionKeysPath` (`keys` next to the panel by default, readable only by the panel's account), so sessions survive a restart. Whoever has them can forge a session, so keep that directory out of backups and shared storage; deleting it signs everyone out. ASP.NET Core warns at startup that the keys are not encrypted: a key to encrypt them would have to be stored next to them, so the directory's permissions protect them instead.

### Request limits

Each client address may make a limited number of requests per minute. The panel's static files (scripts, styles, images and pages) have an allowance of their own, so reloading the panel does not use up the limit for everything else. A path that names no file counts against the general limit. Each step of signing in, changing one's own password or two-factor authentication, and the first-run setup have stricter limits of their own. So do changing nodes and calls that make the panel contact a daemon (pairing, *Ping*, trusting a key and reading the load): 120 in five minutes together, enough to ping every node the page can list once.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Security__RateLimit__Enabled` | `true` | Switches the two limits below off; each address may then make 10,000 requests per minute of each kind |
| `Security__RateLimit__RequestsPerMinute` | `120` | Requests per minute from one address, except for static files |
| `Security__RateLimit__StaticFilesPerMinute` | `600` | Requests per minute from one address for static files |
| `Security__RateLimit__GroupIpv6Networks` | `false` | Counts all addresses of one IPv6 network as one client, for these limits, the sign-in and setup limits, lockouts and the audit log's throttle. One IPv6 connection usually has a whole network, so without it a client can take a new address for every request. Everyone in a shared network, such as an office, then shares the limits |
| `Security__RateLimit__Ipv6PrefixLength` | `64` | The size of that network, from 32 to 128. Some providers give each customer a /56 or a /48 |

Behind a reverse proxy, the limits see each client's own address only if the proxy is trusted (see [Running behind a reverse proxy](#running-behind-a-reverse-proxy)).

### Failed sign-ins

One address may try to sign in 10 times in five minutes, whatever the outcome (`429` after that). On top of it, the panel counts wrong passwords for each username:

- **For each address.** By default the fifth failure within 15 minutes locks the username for that address, for 5 minutes. This applies to everyone.
- **For all addresses together.** 15 failures within 15 minutes lock it for 15 minutes everywhere, so that somebody with many addresses cannot go on guessing. Anyone who knows a username can cause this, so it leaves out the clients the account knows:
  - **Known addresses.** An address the account signed in from stays known for 30 days after the last sign-in from it, up to 20 addresses for one account. An IPv6 network counts as one address if `GroupIpv6Networks` is on. The first sign-in from a new address is recorded in the audit log as `User.AddressRemembered`.
  - **Known browsers.** Signing in gives the browser a cookie (`__Host-HedgehogDevice`) that stays valid for 90 days, wherever the browser is. It is encrypted, belongs to the account signed in to last in that browser, and holds nothing secret. It does not sign anybody in; signing out leaves it in place. After 5 failures with it within 15 minutes, for example with a stolen copy, it counts for nothing for 15 minutes.

  Failures of known clients do not count towards this limit either.

While locked, sign-ins are refused with `423` and the time left, without checking the password; even the right one does not get in. When a lock ends while its failures still count, one more failure locks again. An attempt counts from the moment it arrives until its password turns out to be right, so sending many at the same time does not get more passwords checked. A username without an account is counted and answered in the same way as one with an account.

With the mode **slow down** (`delay`), nothing is locked for a fixed time. From the failure that would lock on, the next attempt has to wait: 2 seconds, then 4, 8 and so on, up to 5 minutes. An attempt that comes too early is refused at once with the time left. This spares people who mistype their password a long lockout. **It does not protect the owner of an account from somebody who keeps trying**, because the attacker takes every free attempt. In both modes, what protects the owner is the known address and the known browser. As long as such an attack lasts, the owner cannot count on getting in from an address and a browser that are both new to the account.

Changing or setting a password makes the account forget all its known addresses and browsers, because somebody who knew the old password may be among them. Only the browser and address where users change their own password are known again; with [two-factor authentication](#two-factor-authentication), only if they were known before. The browsers, but not the addresses, are also forgotten when a password hash is upgraded at a sign-in, for example after raising the work factor.

**Switch known addresses off** (`TrustKnownAddresses`) if users share an address with people you do not trust, such as in a company network, a dormitory or a public Wi-Fi: everybody behind the same address gets the exemption. Known browsers keep working. The limit for each address has no exceptions, so people who share an address always share that limit too.

An administrator changes all of this under **Settings → Failed sign-ins** (`GET`/`PUT /api/admin/settings/lockout`, with any of the names below in camel case, such as `{ "mode": "delay", "maxFailedAttempts": 8 }`). A value set there counts instead of the configured one, until *Reset to defaults* (`{ "useDefault": true }`) goes back to the configuration for all of them. Changes apply to the next attempts; locks that are running run out. Each change is recorded as `Security.LockoutSettingsUpdated` with the values before and after. A configured value outside its range stops the panel at startup.

| Setting | Default | Range | Meaning |
| --- | --- | --- | --- |
| `Security__Lockout__Mode` | `Lock` | `Lock`, `Delay` | Lock for a fixed time, or slow down |
| `Security__Lockout__WindowMinutes` | `15` | 1–1440 | How long a failure counts |
| `Security__Lockout__MaxFailedAttempts` | `5` | 1–100 | Failures from one address |
| `Security__Lockout__LockoutMinutes` | `5` | 1–1440 | How long they lock the username for that address |
| `Security__Lockout__AccountLimitEnabled` | `true` | | Whether failures from all addresses together count. Without it, somebody with many addresses can go on guessing the password of one account; the panel logs a warning about it when it is switched off and at every start |
| `Security__Lockout__AccountMaxFailedAttempts` | `15` | 1–1000 | Failures from all addresses together |
| `Security__Lockout__AccountLockoutMinutes` | `15` | 1–1440 | How long they lock the username everywhere |
| `Security__Lockout__DelaySeconds` | `2` | 1–3600 | The first wait when slowing down |
| `Security__Lockout__MaxDelaySeconds` | `300` | 1–86400 | The longest wait, not shorter than the first |
| `Security__Lockout__TrustKnownAddresses` | `true` | | Leave known addresses out of the limit for all addresses |
| `Security__Lockout__KnownAddressDays` | `30` | 1–365 | How long an address stays known after a sign-in |
| `Security__Lockout__TrustDevices` | `true` | | Leave known browsers out of it, and give browsers the cookie for that |
| `Security__Lockout__DeviceDays` | `90` | 1–365 | How long a browser stays known after a sign-in |
| `Security__Lockout__DeviceMaxFailedAttempts` | `5` | 1–100 | Failures after which a known browser counts as unknown |
| `Security__Lockout__DeviceLockoutMinutes` | `15` | 1–1440 | For how long it does |

To unlock a user, use the lock button in the user's row under **Administration → Users**, or `POST /api/admin/users/{username}/unlock`. It lifts every lock on the username and ends the wait after [wrong codes](#wrong-codes); with `{ "clientIp": "203.0.113.5" }`, only the one for that address and the one for all addresses. Failures and locks are kept in memory, so restarting the panel clears them too. Known addresses and the settings are stored in the database.

---
## Passwords

The panel hashes passwords itself with bcrypt; the database only ever sees the hash. Hashes made with older settings, including those written by PostgreSQL's `crypt()` in earlier versions and by the seed data in `create.sql`, keep working and are replaced when their owner next signs in.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Security__Passwords__MinLength` | `12` | The shortest password that can be set, from 1 to 64 characters. Any other value stops the panel at startup. An administrator can set another minimum in the panel |
| `Security__Passwords__WorkFactor` | `12` | bcrypt work factor; each step doubles the time a hash takes. Below 10 is refused outside Development |
| `Security__Passwords__UsePepper` | `false` | Also mixes a secret kept outside the database into every hash, so a copy of the database alone is not enough to guess passwords |
| `Security__Passwords__Pepper` | empty | The pepper itself, at least 32 bytes. When empty, it is read from the pepper file |
| `Security__Passwords__PepperFile` | `data/password-pepper` | Where the pepper is kept; created on the first start with the pepper turned on |

> [!WARNING]
> With the pepper on, **back up the pepper file together with the database.** Without it nobody can sign in, and a new pepper cannot bring the old passwords back. The panel refuses to start rather than lock accounts out: when the pepper is turned off while passwords still depend on it, or when the pepper file is missing while such passwords exist.

### Which passwords are accepted

A new password needs at least 12 characters by default. An administrator changes the minimum under **Settings → Passwords** (`GET`/`PUT /api/admin/settings/passwords` with `{ "minLength": 14 }`). That value then counts instead of the configured one, until *Reset to default* (`{ "useDefault": true }`) goes back to it. Each change is recorded in the audit log as `Security.PasswordSettingsUpdated`. A minimum below 8 is possible, for development; the panel logs a warning about it when it is set and at every start.

The minimum applies wherever a password is set: to new accounts, in the first-run setup, and when a password is changed or set by an administrator. Passwords that are already set keep working, even shorter ones. Whatever the minimum is, the panel refuses:

- an empty password, or one of spaces only;
- more than 256 characters;
- in production mode, `admin123` for `admin` and `user123` for `default_user`, because the panel would lock those accounts at its next start.

### Changing a password

- **Your own**, under **Account settings** (`POST /api/account/password` with `currentPassword` and `newPassword`). It takes the current password, and the new one has to differ from it. After 5 wrong guesses in 15 minutes the session has to wait, whatever address they came from; all sessions of an account together have 15. This does not lock signing in.
- **Somebody else's**, as an administrator, under **Administration → Users** (`PUT /api/admin/users/{username}/password` with `newPassword`). This also makes an account usable again that a production panel locked because of its public default password. Administrators change their own password only on the account page.

Either way, every session of the account ends at once. Only the browser in which you change your own password stays signed in, with a new session. Changes are recorded in the audit log as `User.PasswordChanged` (failed attempts too) and `User.PasswordSet`, never with a password.

---
## Two-factor authentication

With two-factor authentication on, signing in takes the password and then a six-digit code from an authenticator app on the phone, such as Aegis, 2FAS or Google Authenticator (TOTP, RFC 6238). A stolen password alone is then no use to anyone. Every user turns it on for their own account; it is off until then. It works without any other service.

- **Turning it on**, under **Account settings**. It takes the current password. Scan the QR code, or type the key below it into the app, and enter the code the app shows. Nothing changes before that code is right. The panel then shows ten recovery codes, once.
- **Recovery codes** each take the place of a code from the app once, for example after losing the phone. Keep them somewhere else than on that phone. The panel stores only hashes and says when three or fewer are left. New ones, which replace all the old ones, take the current password and a code.
- **Turning it off** takes the current password and a code or a recovery code.

Turning it on or off ends every other session of the account and makes it forget the browsers and addresses it knew (see [Failed sign-ins](#failed-sign-ins)). Changing or setting a password leaves it on.

Between the two steps of signing in, the browser holds a cookie (`__Host-HedgehogSignIn`) for five minutes. It says that the password was right and is no session. The audit log records `User.Login.Success` only after the second step.

### Wrong codes

Whoever gets to the second step knows the password, so wrong codes are limited more strictly than wrong passwords. They count for the account, from whatever address they come, for 30 days. The first four have no consequences. After the fifth, the next code is checked only a minute later, then after two minutes, four and so on, up to a day. That leaves about 380 guesses in the first year, and one chance in 880 that one of them is right.

Somebody who has the password can use this up, but not keep the owner out: each browser and each address that the account knows has the same allowance for itself (unless known browsers and addresses are switched off), and a recovery code always works. **Unlock** under **Administration → Users** ends the wait too. Wrong codes are kept in the database, so restarting the panel does not end it.

Each wrong code is recorded as `User.TwoFactor.CodeFailed`. The user sees a warning in the panel that somebody has the password, until the password is changed or the user says that it was their own mistake.

### Requiring it of administrators

Under **Settings → Two-factor authentication** (`GET`/`PUT /api/admin/settings/two-factor` with `{ "requiredForAdmins": true }`), an administrator who has it on can require it of all administrators. It is off by default. An administrator without it can still sign in, but has the rights of an ordinary user until they turn it on. The panel says so and leads them there, and the rights are back at once. The setting applies to existing sessions too. An administrator who has not turned it on yet is still protected by the password alone, and whoever has that password could turn it on in their place. So let every administrator turn it on first; the list of users shows who has. While it is on, administrators cannot turn their two-factor authentication off.

### A lost phone

With a recovery code, sign in and turn two-factor authentication off and on again with the new phone. Without one:

- **An administrator** resets it under **Administration → Users** (`DELETE /api/admin/users/{username}/two-factor`), but not their own. The list shows who has it on.
- **On the server**, when no administrator can sign in:
  ```sh
  docker compose exec panel dotnet HedgehogPanel.dll reset-two-factor <username>
  ```
  Without Docker, run `dotnet HedgehogPanel.dll reset-two-factor <username>` in the panel's directory, with the same settings as the panel. If the panel does not start, use `docker compose run --rm panel reset-two-factor <username>`.

Either way it is off afterwards, every session of the user ends, and the audit log records `User.TwoFactor.Reset`. The password alone is enough to sign in until the user turns it on again, so make sure who is asking. If somebody else may know the password, set a new one first.

### The secret key and the clock

The panel has to be able to read the app's secret, so it is stored encrypted, not hashed: with AES-256-GCM, bound to its user, and with the same key as [the daemon tokens](#the-daemon-tokens). **Back that key up.** A panel that finds stored secrets but no key refuses to start. If the key is lost for good, turn two-factor authentication off for everybody (`DELETE FROM user_totp`) and let the users turn it on again.

Codes depend on the time. The panel accepts the current one and the ones 30 seconds before and after it, each only once. The server's clock has to be right, so keep it synchronised (NTP); in Docker that is the clock of the host. If codes are refused although the phone's time is right, check the server's. Recovery codes work whatever the time is.

---
## Audit log

The panel records security events in `user_security_events`: sign-ins and failed attempts, lockouts, refused requests, attempts to reach the admin API, and changes made by administrators. Administrators read them in the panel under **Administration → Audit log**, or with `GET /api/admin/audit`, newest first, one page at a time. Anyone else gets 403, and someone not signed in gets 401.

A client can cause some events with every request: requests refused by the rate limits (`Security.RateLimited`) or because they [came over plain HTTP](#passwords-only-over-https) (`Security.HttpsRequired`), and attempts to reach the admin API without the right (`Security.UnauthorizedAccessAttempt`). These are recorded once per minute for each client address (and for each user, for the admin API), and at most 100 a minute in all. The rest are counted, and at the end of each minute one `Security.EventsSuppressed` event per kind gives their number and from how many addresses they came. A flood shows in the log without a database write for every request.

| Parameter | Meaning |
| --- | --- |
| `eventType` | The exact type, such as `User.Login.Failed`, or up to 25 separated by commas |
| `userId` | Events about this user or performed by them |
| `username` | The same for the account with this name, plus events that only name it, such as a failed sign-in with a name that has no account |
| `success` | `true` or `false` |
| `from`, `to` | ISO 8601 times; `from` is included, `to` is not. Without an offset the time is UTC. Write the `+` of an offset as `%2B` |
| `ipAddress` | The client address exactly as recorded |
| `limit` | Events per page, 1 to 200; 50 by default |
| `cursor` | The `nextCursor` of the previous page. It is `null` on the last page |

Events are kept for 365 days by default; an administrator changes it under **Settings → Audit log** (`GET`/`PUT /api/admin/settings/audit`). It can be 0, which keeps events for good, or from 30 to 3650 days: no shorter, so an administrator's account in the wrong hands cannot erase the traces of what it did by shortening it. Older events are deleted every hour, in batches. Each change of the retention is recorded as `Security.AuditRetentionUpdated`, and each run that deletes something as `Audit.Pruned`, with how many events and up to when.

Each event shows its type, time, outcome, the user and the administrator involved, the client address, the user agent (cut to 512 characters), and `details`: the parts of the stored metadata the panel lists as safe to show. The user agent, the request path and a typed username come from the client, so a page that shows them must escape them. All text is stored with control characters written out (a line break as `\n`), and text in the metadata is cut to 512 characters. An event the database does not take is reported as an error in the panel's log.

---
## Connecting a daemon to the panel

A node is the panel's record of one machine running a daemon. Adding a node and pairing it takes four steps, all on the **Nodes** page, which only admins can open. Other users are told just the name and status of the nodes their own servers run on; `GET /api/nodes` answers them with nothing else.

1. **Start the daemon.** A daemon that has no panel paired yet prints a one-time code at startup (`Pairing code: K7QM-3XRA-5FQ2`) and writes it to `./data/pairing-code`. To get a new code, run `hedgehog-daemon pair` in the daemon's directory; any earlier code stops working. A code is valid for 15 minutes and can be used once.
2. **Add the node.** Choose *Add node* and enter a name, the address of the machine and the daemon's port (50051 by default).
3. **Pair it.** The pairing dialog opens right after, or use *Pair* on the node. Enter the whole code, all three parts; case and the dashes do not matter. The panel checks the daemon's TLS key against the third part, and its protocol version, before it sends the code. It sends only the first two parts and pins the key to the node (see [TLS and the daemon's key](#tls-and-the-daemons-key)).
4. **Check on it.** *Ping* asks the daemon for a handshake, and the node's details show its versions, when it was last seen and the load of its host (CPU, memory, processes, uptime).

Paired nodes are also checked in the background, every 30 seconds by default, so their status stays current.

### What a status means

| Status | Meaning |
| --- | --- |
| Unpaired | The node has no daemon token yet. |
| Online | The daemon answered the last check and its protocol works with this panel. |
| Offline | The daemon could not be reached, did not answer in time, or the node's address is unusable or [not allowed](#which-addresses-the-panel-connects-to). The error is shown. |
| Incompatible | The daemon answered, but its protocol version cannot work with this panel. Pairing and reading the load are blocked until the daemon is updated. |
| Key changed | The daemon presented a different TLS key from the one pinned for the node. The panel sends it nothing until you trust the new key. |
| Unknown | The daemon failed in some other way, for example it rejected the panel's token. The error is shown. |

A daemon on a different minor protocol version works with limited features, and one on a pre-release protocol gets a warning. Both are marked on the node.

### Which addresses the panel connects to

Daemons run on private networks, in a VPN such as Tailscale or on the panel's own machine, so the panel connects to all of those. It never connects to addresses that no daemon can have, whatever the settings say:

- link-local addresses (`169.254.0.0/16`, `fe80::/10`), which include the metadata services of cloud providers, and `fd00:ec2::254`;
- unspecified (`0.0.0.0/8`, `::`), multicast, broadcast and reserved addresses (`224.0.0.0/4`, `240.0.0.0/4`, `ff00::/8`).

`Daemon__AllowedNetworks` and `Daemon__DeniedNetworks` narrow it further. Both take addresses and CIDR networks separated by semicolons, for example `10.0.0.0/8;100.64.0.0/10`. When the first is set, the panel connects only to what is on it; the second wins over the first. An entry that cannot be read stops the panel at startup. An IPv6 address that leads to an IPv4 address (mapped, IPv4-compatible, NAT64 `64:ff9b::/96` or 6to4) is refused when that IPv4 address is. A NAT64 or 6to4 address has to be on the allow list itself; the IPv4 network behind it is not enough.

An IP address is checked when the node is added or changed. A host name is looked up and checked on every connection, and the panel connects only to the addresses it has just checked. It connects directly, never through a proxy from `HTTP_PROXY` or `HTTPS_PROXY`. A node that already has an address that is not allowed stays, goes *Offline* and shows the reason.

Before a node is paired, the panel connects to its address only while someone pairs it, and sends no more than the TLS handshake until the daemon's key has matched the third part of the code; then come a health check without credentials and the first two parts of the code with the panel's UUID and name. With `UseTls` off or `AllowInsecureConnections` on no key is checked, so the health check and the code go to whoever answers.

### Changing a node's address

`PUT /api/nodes/{id}` changes a node's name, address, port and description. What another address or port means for the pairing depends on whether the daemon's key protects the token:

- **With TLS and a pinned key** the node stays paired. The daemon at the new address has to present that key, or a certificate that one of your own certificate authorities issued for the new address. Any other gets nothing, and the node gets the status *Key changed*.
- **Otherwise** (`UseTls` off, `AllowInsecureConnections` on, or no key pinned yet) the panel forgets the token and everything else it knew about the daemon, because the token would go to whoever answers at the new address. The answer says `"pairingRemoved": true`, and the node has to be paired again.

### TLS and the daemon's key

The panel talks to daemons over TLS 1.3 only, with AES-256-GCM or ChaCha20-Poly1305. The key exchange is the hybrid post-quantum `X25519MLKEM768` where the panel's OpenSSL supports it (3.5 or newer, as in the Docker image), and `X25519` otherwise. [SECURITY.md](SECURITY.md) explains what is post-quantum and what is not yet.

A daemon brings its own self-signed certificate, so no certificate authority is involved. Instead, the panel pins the daemon's key: the SHA-256 of its public key, shown as `SHA256:…` in the node's details, the same way the daemon prints it.

- **Pairing.** The third part of the pairing code is an HMAC of the daemon's key, keyed with the first two parts. The panel checks the key it sees against it before it sends anything. Someone between the panel and the daemon does not know the first two parts, so they cannot make a check that matches their own key. A mismatch is refused, and the code is not sent.
- **Nodes paired before TLS.** The panel pins the key it meets at the first TLS connection and logs a warning. Compare the fingerprint in the node's details with the one the daemon prints at startup.
- **A changed key.** A daemon that presents another key gets the status *Key changed*, and the panel sends it nothing, not even its token. If the change is expected, for example after `hedgehog-daemon rotate-certificate`, choose *Trust new key*. Then paste the fingerprint the daemon prints, or upload its certificate (`tls-cert.pem`, never the key). The panel connects and pins the key only if the daemon presents exactly that key. Take the fingerprint from the daemon's machine, not from the error message.
- **Your own certificate authority.** Under *Panel settings → Daemon certificate authorities*, admins can add the certificates of authorities they issue daemon certificates from. A daemon certificate one of them issued for the node's address (as an IP address or DNS name in the certificate) is accepted in place of the pinned key, and the panel pins the new key. Anyone who controls such an authority can vouch for any daemon at an address it names, so add only your own.

### Configuration

The `Daemon` section of `appsettings.json`, or environment variables written as `Daemon__PollIntervalSeconds`:

| Setting | Default | Meaning |
| --- | --- | --- |
| `RequestTimeoutSeconds` | `10` | Deadline of every call to a daemon |
| `RetryCount` | `3` | Retries of a call that failed as unavailable or timed out; pairing is never retried |
| `RetryDelayMilliseconds` | `200` | Wait before the first retry; each further retry waits longer |
| `UseTls` | `true` | TLS to daemons. Switch it off only for development, against a daemon with `tls_mode = "disabled"`; pairing codes then have two parts |
| `AllowInsecureConnections` | `false` | Accept any daemon key. For development only: it removes the protection TLS gives |
| `AllowedNetworks` | empty | The only addresses and CIDR networks daemons may be at, separated by semicolons. Empty allows all except those that are [always refused](#which-addresses-the-panel-connects-to) |
| `DeniedNetworks` | empty | Addresses and CIDR networks the panel does not connect to, separated by semicolons. Wins over `AllowedNetworks` |
| `PollingEnabled` | `true` | Switches the background checks off |
| `PollIntervalSeconds` | `30` | Pause between rounds of checks |
| `PollMaxParallelism` | `8` | How many daemons are checked at once |

### The panel's identity

A daemon trusts a panel by the token it issued and the panel's UUID, which the panel keeps in `data/panel-identity` next to itself, not in the database. A fresh install pointed at the same database therefore has a new identity: the daemons it was paired with accept only a handshake from it, so *Ping* still works but the load cannot be read. The node details say so. To get out of it, pair the node again with a new code.

Keep `data/panel-identity` with the panel (in Docker, on a volume), so that an update does not change the identity.

### The daemon tokens

The token a daemon issued is stored encrypted (AES-256-GCM) in `nodes.daemon_token`, bound to its node, and never sent to the browser. The key is kept outside the database, in `data/secret-key` (created on first start, readable only by the panel's account), or given as `Security__SecretKey` (32 bytes, Base64). Tokens stored in plain text by earlier versions are encrypted at the next start.

Back the key up with the panel identity. The same key protects the secrets for [two-factor authentication](#two-factor-authentication). A panel that finds encrypted tokens but no key refuses to start rather than create a new key that cannot read them. If the key is lost for good, clear the tokens (`UPDATE nodes SET daemon_token = NULL`) and pair the nodes again.

### Known limitations

- **The daemon's certificate is not post-quantum.** It is signed with ECDSA P-256; see [SECURITY.md](SECURITY.md).
- Nodes cannot be edited or deleted from the page yet, only through the API.
