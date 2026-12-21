# Auth

Status: **approved**. Feature folders: `src/Auth/` (sign-up, sign-in, tokens, codes) and `src/Users/` (the account, `me`). Auth calls `IUserService`; it never touches the user repository (see software-design, section 1). Edge cases are tagged `[?]` (not discussed), `[ok]` (real) or `[x]` (dropped).

## 1. Decisions

| # | Decision | Why |
|---|----------|-----|
| A1 | Email + password only. No OAuth, no magic link | Smallest surface. OAuth can come later through its own table |
| A2 | JWT access token (~15 min) + opaque refresh token (~30 days) | Chosen by the user |
| A3 | Refresh token lives in **PostgreSQL**, stored as a SHA-256 hash | Durable, revocable, a DB leak gives no usable token |
| A4 | Email verification and password reset use a **6-digit code in Redis** | Native TTL, atomic consume, losing Redis only costs a resend |
| A5 | One user = one account. No organizations, no roles in v1 | Teams change the data model; decide before, not after |
| A6 | Sign-in is refused until the email is verified | A mail product must not send to unverified addresses |
| A7 | Password hashing with ASP.NET `PasswordHasher<T>` (PBKDF2) `[ok]`. Argon2id dropped | No custom crypto, no extra package. Strength comes from `IterationCount` (4.3) |
| A8 | Email delivery behind `IEmailSender`. v1 implementation only logs the code (dev) | Avoids a circular dependency on the mail product itself |
| A9 | Refresh token travels in an `HttpOnly` cookie only `[ok]`. No JSON body option | The client is a web app. A script cannot read the cookie, so XSS cannot steal the token |
| A10 | Non-ASCII email addresses are rejected in v1 `[ok]` | Avoids lookalike (homograph) accounts |
| A11 | Verifying the email does not sign the user in; the client calls `sign-in` `[ok]` | Keeps token issuing in one place |

## 2. Endpoints

| Method | Route | Purpose |
|--------|-------|---------|
| POST | `/api/auth/sign-up` | Create the account, send the verification code. `202` |
| POST | `/api/auth/verify-email` | `email + code` |
| POST | `/api/auth/resend-verification` | New code. Always `202` |
| POST | `/api/auth/forgot-password` | Send a reset code. Always `202` |
| POST | `/api/auth/sign-in` | Returns access + refresh token |
| POST | `/api/auth/refresh` | Rotates the refresh token |
| POST | `/api/auth/sign-out` | Revokes the whole session (the token's family). Always `204` |
| GET | `/api/users/me` | Current user (`Id`, `Email`, `DisplayName`, `EmailVerified`) |

Later (own plans): reset-password, change-password, sign-out-all, API keys for sending mail, roles, OAuth, MFA, account deletion, change email.

## 3. Data

### 3.1 PostgreSQL: `User`

| Column | Type | Notes |
|--------|------|-------|
| `Id` | uuid | PK |
| `Email` | text | Trimmed and lowercased (invariant) before saving. **Unique index**. All lookups use it |
| `EmailVerifiedAt` | timestamptz null | null = not verified |
| `PasswordHash` | text | Never returned, never logged |
| `DisplayName` | text | |
| `Status` | smallint | `PendingVerification`, `Active`, `Locked`, `Disabled` |
| `PasswordChangedAt` | timestamptz null | |
| `LastLoginAt` | timestamptz null | |
| `CreatedAt` / `UpdatedAt` | timestamptz | UTC always |

Failed-login counters and lockout live in Redis (3.3), not in this table.

Email normalization: trim + lowercase, stored in the single `Email` column (the original casing is not kept). Do not strip `+tag` or dots (that is a provider rule). Every email input (sign-up, sign-in, resend, forgot, Redis keys) goes through one helper, `EmailNormalizer.Normalize`. Alternative if this proves fragile: `citext` column.

### 3.2 PostgreSQL: `RefreshToken`

| Column | Type | Notes |
|--------|------|-------|
| `Id` | uuid | PK |
| `UserId` | uuid | FK, index |
| `FamilyId` | uuid | All tokens from one sign-in share it. Goes in the JWT as `sid` |
| `TokenHash` | text | SHA-256 of the random token. The raw token is shown once. Unique index |
| `CreatedAt`, `ExpiresAt` | timestamptz | |
| `RevokedAt` | timestamptz null | |
| `ReplacedByTokenId` | uuid null | Rotation chain |
| `UserAgent`, `IpAddress` | text | Audit and a future "active sessions" screen |

### 3.3 Redis keys

| Key | Value | TTL | Purpose |
|-----|-------|-----|---------|
| `verify:{emailNormalized}` | HMAC of the code (server secret, never the code or a bare hash) | 10 min | Email verification code |
| `verify:{emailNormalized}:attempts` | counter | 10 min | Wrong guesses |
| `verify:{emailNormalized}:cooldown` | flag | 60 s | Resend throttle |
| `reset:{emailNormalized}` (+ `:attempts`, `:cooldown`) | same shape | 15 min | Password reset code. Written by `forgot-password` |
| `login:fail:{emailNormalized}` | counter | 15 min | Failed sign-ins, drives lockout |

Keys use the email, not the `userId`, because the caller is not authenticated yet.

## 4. Configuration

Settings of the chosen technologies that this feature needs to work safely. Business numbers (attempts, cooldowns, limits) are not here; they sit in the edge cases they belong to.

### 4.1 PostgreSQL

| Setting | Value | Why |
|---------|-------|-----|
| Unique index `User(Email)` | required, created in the same migration as the `User` table | The race in `SU3` is decided by the database. A later migration leaves a window with duplicate accounts, and it only fails in production |
| Unique index `RefreshToken(TokenHash)`; indexes on `UserId` and `FamilyId` | required | Lookup on refresh and sign-out |
| Timestamps | `timestamptz`, the app writes UTC | No timezone drift in expiry checks |
| Refresh rotation | one transaction, `UPDATE ... WHERE RevokedAt IS NULL` (or `SELECT ... FOR UPDATE`) | Two parallel refresh calls cannot rotate the same row (`RF5`) |
| Connection string | secret store, `SSL Mode=Require` outside local dev | No credentials in the repo, no clear-text link |

### 4.2 Redis

| Setting | Value | Why |
|---------|-------|-----|
| Version | 6.2 or newer | `GETDEL` |
| `maxmemory-policy` | `noeviction` | Eviction would drop codes and `login:fail` counters. A dropped counter lifts a lockout |
| Persistence | AOF `everysec` `[ok]` | A restart with no persistence resets every lockout window. Losing codes only costs a resend (A4) |
| Access | `requirepass` or an ACL user limited to `GET`, `GETDEL`, `SET`, `INCR`, `EXPIRE`, `DEL`; private network; TLS outside local dev | A reachable Redis lets anyone read codes or reset counters |
| `docker-compose.yml` | port published to localhost only; `requirepass` set; data volume only if AOF is on `[ok]` | Dev stays off the network. A container restart without persistence wipes lockout counters, so dev behavior differs from the intended one |
| Client timeouts | connect and command about 1 s `[ok]` | An outage fails fast, so `sign-up` still answers `202` instead of hanging |
| Key prefix | per environment | Dev and test never share codes or counters |

### 4.3 ASP.NET Core

| Setting | Value | Why |
|---------|-------|-----|
| JWT bearer validation | validate issuer, audience, lifetime and signing key; `ValidAlgorithms` pinned (`HS256` `[ok]`) | Rejects `alg=none` and algorithm confusion |
| `ClockSkew` | 30 s `[ok]` (default is 5 min) | The default stretches the 15 min access token to 20 min |
| Signing keys | resolved by `kid`, loaded from the secret store | Rotation without logging everyone out |
| `PasswordHasherOptions.IterationCount` | 600,000 or more `[ok]` (default 100,000) | PBKDF2-SHA256 needs a higher count today |
| Rate limiter (`AddRateLimiter`) | policy on anonymous `/api/auth/*`, partitioned by client IP | Per-IP limit of `SI3` and `RV2` |
| `ForwardedHeaders` | known proxies only | Behind a proxy the IP is otherwise missing or spoofable through `X-Forwarded-For` |
| HTTPS | redirection + HSTS | HTTPS only |
| CORS | explicit origin list; credentials only if A9 = cookie | No wildcard with credentials |
| Refresh cookie (if A9 = cookie) | `HttpOnly`, `Secure`, `SameSite=Strict` `[ok]` (app and API share the same site), path `/api/auth` | Script cannot read it, sent only to the auth routes |
| Request body size limit | small, for example 8 KB `[ok]` | Cheap guard against oversized bodies before they are parsed |
| Logging | no request body logging; redact `Authorization` and cookies | Passwords and tokens never reach logs |

## 5. Edge cases (security)

### 5.1 `POST /api/auth/sign-up`

Body: `{ email, password, displayName }`. Success: `202`.

- `SU1` `[ok]` Email already **verified** → same `202`, plus a "you already have an account" email. No `409`: it would reveal that the email exists.
- `SU2` `[ok]` Email exists, **not verified** → same `202`. Keep the row, do not overwrite the password (an attacker must not take over a pending account), send a new code within the resend cooldown (60 s) and the hourly cap (5 per email).
- `SU3` `[ok]` Two simultaneous sign-ups, same email → the unique index decides; the violation maps to the duplicate response (`SU1`/`SU2`), never `500`.
- `SU4` `[ok]` `A@x.com` and `a@x.com` → the same account (`EmailNormalizer`), so case cannot create a duplicate.
- `SU5` `[ok]` Oversized email (over 254), display name (over 100) or password (over 128) → `400` before any hashing (DoS). Limits: email 254, display name 100, password 128.
- `SU6` `[ok]` Redis or `IEmailSender` fails → user stays created, still `202`. Never `500`, never roll the user back; `resend` fixes it later. The failure is not visible to the caller.

### 5.2 `POST /api/auth/verify-email`

Body: `{ email, code }`.

- `VE1` `[ok]` Brute force of the code → 5 wrong guesses delete it. Later guesses get the same `400` as a missing code.
- `VE2` `[ok]` Unknown email, wrong code and expired code → the same `400` (no enumeration).
- `VE3` `[ok]` Two calls with the right code at once → only one consumes it (atomic `GETDEL`).
- `VE4` `[ok]` Already verified → idempotent success, no state change.
- `VE5` `[ok]` `Locked` or `Disabled` account → verifying must not turn it `Active`.

### 5.3 `POST /api/auth/resend-verification`

Body: `{ email }`. Always `202`.

- `RV1` `[ok]` Unknown email, already verified, inside cooldown, hourly cap reached → all `202` with the same body and similar timing, nothing sent. The caller cannot probe accounts or learn the throttle state.
- `RV2` `[ok]` Spam of a third party's mailbox → a 60 s cooldown and 5 per hour per email, **plus** a per-IP rate limit (20 per minute), so one IP cannot sweep many addresses.
- `RV3` `[ok]` Redis down → `503`. A silent `202` would hide that no code was sent.

### 5.4 `POST /api/auth/forgot-password`

Body: `{ email }`. Always `202`.

- `FP1` `[ok]` Unknown email, `Locked` or `Disabled` account → `202`, nothing sent, same timing as a known email (send off the request path).
- `FP2` `[ok]` Spam of a third party's mailbox → same limits as `RV2`.
- `FP3` `[ok]` Email **not verified** → `202`, nothing sent, same timing. A reset code to an unverified address must not prove ownership. The user goes through `resend-verification`.
- `FP4` `[ok]` Redis down → `503`, same as `RV3`.

### 5.5 `POST /api/auth/sign-in`

Body: `{ email, password }`. Success: access + refresh token.

- `SI1` `[ok]` Unknown email vs wrong password → same response and similar timing (hash a dummy password when the user does not exist).
- `SI2` `[ok]` Brute force on one account → lockout after 5 failures within 15 min. The lockout answer is the same generic failure, not a distinct `429`, so it does not confirm the account exists.
- `SI3` `[ok]` Brute force spread over many accounts or IPs → per-IP rate limit (20 per minute). Lockout alone lets an attacker lock a victim out; rate limit alone lets distributed guessing through.
- `SI4` `[ok]` Email **not verified** and the password is right → `403` with a distinct code so the client offers "resend". The password is checked first, so a caller without it learns nothing.
- `SI5` `[ok]` `Locked` or `Disabled` → the same generic failure as a wrong password.
- `SI6` `[ok]` Password over 128 characters → `400` before hashing (max 128).
- `SI7` `[ok]` Each sign-in opens a new family, so a stolen session cannot be extended by the thief signing in again.

### 5.6 `POST /api/auth/refresh`

Body or cookie: the refresh token. Success: new access + refresh token.

- `RF1` `[ok]` Unknown, blank, expired or revoked token → `401`, no detail.
- `RF2` `[ok]` Rotated token used again after the grace window → revoke the whole family (theft). Both the thief and the owner must sign in again.
- `RF3` `[ok]` Replay inside 10 s → within 10 s, counted from the rotation, issue a sibling token in the same family and leave the first successor alive (only hashes are stored, so the same successor cannot be returned). No revoke. The window must not be reachable when the family is dead or the account is blocked.
- `RF4` `[ok]` User `Locked` or `Disabled` → `401` and revoke the family.
- `RF5` `[ok]` Two refresh calls at once with a live token → exactly one rotation wins, the other falls under `RF3`. No double-spend that leaves two live branches outside the grace rule.

### 5.7 `POST /api/auth/sign-out`

Body or cookie: the refresh token. Always `204`.

- `SO1` `[ok]` Unknown, expired, blank or already revoked token → still `204`, no state leak.
- `SO2` `[ok]` A rotated (old) token still ends the session: the whole family is revoked, so a sibling token from a grace replay dies too. Other families of the user stay alive.
- `SO3` `[ok]` One user's token must never revoke another user's family. The family comes from the token hash only, never from a request field.
- `SO4` `[ok]` Access token stays valid up to the access token lifetime (15 min). Accepted in v1.

### 5.8 `GET /api/users/me`

Header: `Authorization: Bearer <access token>`.

- `ME1` `[ok]` No token, expired, bad signature → `401`.
- `ME2` `[ok]` `alg=none` or another algorithm → `401` (the algorithm is pinned).
- `ME3` `[ok]` Token signed with an old `kid` during rotation → still valid until it expires (old keys stay in the validation set).
- `ME4` `[ok]` `Locked` or `Disabled` account with a valid token → `403`. The status is read from the DB on each call, so a block takes effect at once.
- `ME5` `[ok]` The response never contains `PasswordHash` or internal fields; it returns the caller's own data only, from the token `sub`.

### 5.9 Cross-cutting

- `X1` `[ok]` A code is never in a `GET` link, so mail scanners cannot consume it. Verify and reset are `POST`.
- `X2` `[ok]` Logs never contain passwords, codes, tokens, hashes, or full emails at info level.
- `X3` `[ok]` Codes come from `RandomNumberGenerator`, never `Random`. A new code overwrites the old one and resets the attempts.
- `X4` `[ok]` Passwords keep their end spaces (no trim). The hash is upgraded on sign-in when the hasher reports outdated parameters.
- `X5` `[ok]` HTTPS only. Time uses server UTC (`TimeProvider`).
