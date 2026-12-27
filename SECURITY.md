# Security

## Reporting a vulnerability

Please do not open a public issue. Use GitHub's private reporting: on the repository's **Security** tab, choose **Report a vulnerability**. Describe what you found and how to reproduce it. Leave out real passwords, tokens, keys and pairing codes. Only the latest commit on `master` is supported.

## What is in place

The [README](README.md) describes each of these and its settings.

- **Accounts.** Passwords are hashed by the panel with bcrypt, optionally with a pepper kept outside the database. New ones need at least 12 characters unless configured otherwise. Users change their own password only with the current one, and changing or setting a password signs the account out everywhere else. Repeated failed sign-ins lock the account for the address they come from, or for everyone when they come from many addresses, or slow further attempts down if set so. The second does not apply to addresses and browsers the account signed in from before, so that a stranger who knows a username cannot keep its owner out there. Sign-ins are also rate limited per client.
- **Two-factor authentication.** Every user can protect their account with an authenticator app, and the panel can require it of administrators. A code works once. Wrong ones make the next attempt wait up to a day, for all addresses together, but not for browsers and addresses the account knows. The app's secret is stored encrypted with a key kept outside the database, recovery codes only as hashes.
- **Production and demo mode.** A production panel locks accounts that still use a public default password, and has no administrator until someone completes the first-run setup. A demo panel has public accounts and must never be reachable by people you do not trust.
- **Sessions.** Signing in creates a cookie that page scripts cannot read, and changes are protected against cross-site request forgery. Sessions are recorded in the database, so signing out ends the session itself and a copy of its cookie stops working. Every request checks the session against its record and its account, so deleting or locking an account, changing its password or taking it out of the `admin` group ends its sessions at once. A session lasts at most a lifetime set by an administrator (7 days by default) and ends with the browser unless the user asked to stay signed in and may. An administrator can also set a time without activity after which a session ends, unless it stays signed in. The panel answers only to the host names it is given. It believes forwarded addresses only from proxies it trusts.
- **Browser.** The panel's responses, error pages included, limit what a browser does with them: only the panel's own scripts and styles run, other sites cannot frame or embed the panel, and features it does not use, such as the camera and location, are switched off.
- **Typed text.** The server checks the length of names, e-mails and descriptions and refuses characters that could mislead whatever shows them later, such as control characters and ones that reverse the direction of text. Markup in them is allowed and shown as text.
- **HTTPS.** Outside Development the panel shows no sign-in or setup form over plain HTTP and refuses requests that carry a password, except on `localhost`. Behind a reverse proxy it relies on what a trusted proxy reports.
- **Cookies.** Outside Development browsers send the panel's cookies only over HTTPS (some also to `localhost`). The names of the session cookie, of the one that protects against cross-site request forgery, of the one that marks a browser the account knows and of the one between the two steps of signing in start with `__Host-`, so no other host of the same domain can set them. The last two sign nobody in.
- **Database.** The panel connects as a role that can read and change rows but not the schema; schema changes are applied by a separate step with the administrator role. Connections to a remote database can require TLS.
- **Daemon tokens** are stored encrypted with AES-256-GCM, with the key kept outside the database, and never sent to the browser.
- **TLS to daemons.** Every connection is TLS 1.3, and the panel pins each daemon's key when it pairs. The pairing code's third part lets the panel check the key before it sends the code. A daemon presenting another key is refused until an administrator trusts the new key.
- **Addresses of nodes.** The panel does not connect to addresses no daemon can have, such as cloud metadata services, and settings can limit it to the networks where daemons run. A node moved to another address keeps its token only while a pinned key protects it.

## Cryptography

**Post-quantum**

| Part | Choice | Why it holds up |
| --- | --- | --- |
| Key exchange with daemons | Hybrid `X25519MLKEM768` (ML-KEM-768, FIPS 203, combined with X25519) | Traffic recorded today cannot be decrypted later with a quantum computer. As a hybrid it stays as strong as X25519 even if ML-KEM were ever broken. It needs OpenSSL 3.5 or newer, which the Docker image has; elsewhere the panel falls back to `X25519`. |
| Encryption of daemon traffic | AES-256-GCM or ChaCha20-Poly1305 | Quantum attacks on symmetric ciphers at best halve their strength, and 256-bit keys leave a wide margin. |
| Daemon tokens and two-factor secrets at rest | AES-256-GCM | The same holds for data encrypted at rest. |
| Pinned daemon key | SHA-256 of the public key | Known quantum algorithms do not make finding a matching SHA-256 hash practical. |
| Key check in the pairing code | HMAC-SHA256 keyed with the code's secret part | A symmetric construction; what limits it is its four characters, not quantum computers. Someone posing as the daemon gets one blind guess per pairing attempt (one in 923,521), and a wrong guess makes the panel stop without sending the code. |

**Not post-quantum yet**

- **The daemon's certificate** is signed with ECDSA P-256. A signature only proves who is answering at the moment the connection is made, so breaking it later reveals nothing about recorded traffic. Post-quantum certificates (ML-DSA, FIPS 204) are not yet dependably supported by the daemon's TLS library and .NET. Switching later changes each daemon's key, which the panel would have to pin again.
- **Password hashes** use bcrypt. Quantum computers do not make guessing passwords meaningfully faster, so this is not a weakness specific to them.

## What to keep in mind

- **Back up the secrets with the database.** `data/` holds the panel's identity, the key that decrypts the daemon tokens and the secrets for two-factor authentication and, when it is on, the password pepper. Without them the database alone does not let the panel work again, and anyone who has both can read the tokens and the secrets. The keys that protect sessions are kept apart, in `keys/`, and should not be backed up: they would let anyone with a copy forge a session, and losing them only signs everyone out.
- **Empty `user_sessions` after restoring a database backup** (`TRUNCATE user_sessions`). The backup does not know who has signed out since it was made, so those sessions would be valid again until their lifetime ends.
- **Trusting a daemon key is a decision.** Take the fingerprint from the daemon's machine, never from an error message: an attacker between the panel and the daemon controls what the panel sees. Add only certificate authorities you control, because any of them can vouch for a daemon at an address it names.
- **Development settings remove protection.** `Daemon__UseTls=false` sends tokens in plain text, and `Daemon__AllowInsecureConnections=true` accepts any daemon key. The panel logs a warning at startup for both.
