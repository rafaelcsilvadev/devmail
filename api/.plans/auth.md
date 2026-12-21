# Auth

Status: **draft for discussion**. Items marked `[?]` still need a decision.

Feature folders: `src/Auth/` (sign-up, sign-in, tokens, codes) and `src/Users/` (the account, `me`). Auth calls `IUserService`; it never touches the user repository (see software-design, section 1).

## 1. Decisions taken

| # | Decision | Why |
|---|----------|-----|
| A1 | Email + password only. No OAuth, no magic link | Smallest surface. OAuth can come later through its own table |
| A2 | JWT access token (~15 min) + opaque refresh token (~30 days) | Chosen by the user |
| A3 | Refresh token lives in **PostgreSQL**, stored as a SHA-256 hash | Durable, revocable, a DB leak gives no usable token |
| A4 | Email verification and password reset use a **6-digit code in Redis** | Native TTL, atomic consume, losing Redis only costs a resend |
| A5 | One user = one account. No organizations, no roles in v1 | Teams change the data model; decide before, not after |
| A6 | Sign-in is refused until the email is verified | A mail product must not send to unverified addresses |
| A7 | Password hashing with ASP.NET `PasswordHasher<T>` (PBKDF2) `[?]` Argon2id | No custom crypto |
| A8 | Email delivery behind `IEmailSender`. v1 implementation only logs the code (dev) | Avoids a circular dependency on the mail product itself |

Open: where the client keeps the refresh token (`HttpOnly` cookie for browsers, JSON body for mobile/CLI) `[?]`. Recommend the cookie if the client is a browser app.

## 2. Phases

### v1 (build first)

| Method | Route | Purpose |
|--------|-------|---------|
| POST | `/api/auth/sign-up` | Create the account, send the verification code |
| POST | `/api/auth/verify-email` | `email + code` |
| POST | `/api/auth/resend-verification` | New code. Always `202` |
| POST | `/api/auth/forgot-password` | Send a reset code. Always `202` |
| POST | `/api/auth/sign-in` | Returns access + refresh token |
| POST | `/api/auth/refresh` | Rotates the refresh token |
| POST | `/api/auth/sign-out` | Revokes the whole session (the token's family). Always `204` |
| GET | `/api/users/me` | Current user (`Id`, `Email`, `DisplayName`, `EmailVerified`) |

### v2

| Method | Route | Purpose |
|--------|-------|---------|
| POST | `/api/auth/reset-password` | `email + code + newPassword`, revokes all sessions |
| POST | `/api/auth/change-password` | Authenticated (see 5) |
| POST | `/api/auth/sign-out-all` | Revokes every session of the user |

### Later (own plans)

API keys for sending mail (different lifecycle, scopes, hashing, rotation), roles, OAuth, MFA, account deletion, change email.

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

Email normalization: trim + lowercase, stored in the single `Email` column (the original casing is not kept). Do not strip `+tag` or dots (that is a provider rule). Non-ASCII addresses `[?]` reject in v1.

Because normalization lives only in the application, every email input (sign-up, sign-in, resend, forgot, Redis keys) must go through one helper, for example `EmailNormalizer.Normalize`. A test covers that mixed-case input reaches the same account. Alternative if this proves fragile: `citext` column.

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
| `verify:{emailNormalized}` | HMAC of the code | 10 min | Email verification code |
| `verify:{emailNormalized}:attempts` | counter | 10 min | Wrong guesses |
| `verify:{emailNormalized}:cooldown` | flag | 60 s | Resend throttle |
| `reset:{emailNormalized}` (+ `:attempts`, `:cooldown`) | same shape | 15 min | Password reset code (v2) |
| `login:fail:{emailNormalized}` | counter | 15 min | Failed sign-ins, drives lockout |
| `pwdchanged:{userId}` | timestamp | 15 min (= access token life) | Refuses older access tokens after a password change (v2) |

Keys use the email, not the `userId`, because the caller is not authenticated yet.

## 4. Code rules (Redis)

A 6-digit code has only 1,000,000 combinations, so it needs these rules:

1. **Attempt limit.** 5 wrong guesses delete the code. The user must request a new one.
2. **Store an HMAC of the code** with a server secret, not the code and not a bare SHA-256 (a bare hash of 6 digits breaks in milliseconds).
3. **Resend cooldown** of 60 s plus a cap per hour, so the endpoint cannot spam third parties.
4. A new code overwrites the old one and resets the attempts.
5. Consume with `GETDEL` so a code is used once, even under concurrency.
6. Generate with a cryptographic RNG (`RandomNumberGenerator`), never `Random`.
7. Redis down on sign-up: the user stays created and unverified, `resend` fixes it later. Never return `500` for this and never roll the user back.

## 5. Spec: `POST /api/auth/change-password` (v2)

Authenticated. Body: `{ currentPassword, newPassword }`. Success: `204 No Content`.

Flow (Service):
1. Load the user from the access token `sub`.
2. Check the failure counter, then verify `currentPassword` with the hasher.
3. Validate `newPassword` with the sign-up policy.
4. Reject if `newPassword` equals `currentPassword`.
5. Save the new `PasswordHash`, set `PasswordChangedAt` and `UpdatedAt`.
6. Revoke every refresh-token family of the user **except the current one** (`sid` claim).
7. Write `pwdchanged:{userId}` in Redis so older access tokens are refused.
8. Send a "your password changed" email.

| # | Question | Recommendation |
|---|----------|----------------|
| C1 | Wrong `currentPassword` status | `400` with code `invalid_current_password`. A `401` makes clients refresh and then sign the user out |
| C2 | Current session | Keep it, revoke the others. Needs the `sid` claim |
| C3 | Other access tokens | Redis `pwdchanged:{userId}` checked against the token `iat`. Closes the 15 min window with no DB hit |
| C4 | Brute force on the current password | Same failure counter as sign-in. A stolen access token must not allow free guessing |

Edge cases:
- New equals current → `400`.
- Account `Disabled` or `Locked` with a valid token → `403`.
- Two concurrent changes → last write wins, no extra locking in v1.
- Redis down at step 7 → change already saved; log and continue.
- Email send fails → do not roll back.
- Never log either password.

Tests first (red):
1. correct current + valid new → `204`, hash differs, `PasswordChangedAt` set.
2. wrong current → `400`, hash unchanged, failure counter +1.
3. new equals current → `400`.
4. weak or too long new password → `400`.
5. other families revoked, current family kept.
6. no token → `401`.

## 6. Edge cases

### Sign-up
- Email already verified → do not reveal. Always `202`; send a "you already have an account" email `[?]` (alternative: `409`, leaks existence). Recommend `202`.
- Email exists, not verified → keep the row, do not overwrite the password, send a new code.
- Two simultaneous sign-ups with the same email → the unique index decides; map the unique violation to the same response as a duplicate, never `500`.
- Case variants (`A@x.com` / `a@x.com`) → same account, because `Email` is always saved lowercase.
- Limits: email max 254, display name max 100, password 10 to 128 chars (a long password is a hashing DoS vector). Whitespace-only fields rejected.

### Password
- Minimum 10, no composition rules. Breached-password check `[?]` skip in v1.
- Equal to email or display name → reject.
- Spaces at the ends belong to the password: do not trim.
- Rehash on sign-in when the hasher reports outdated parameters.

### Sign-in
- Unknown email and wrong password → same response, similar timing (hash a dummy password when the user does not exist).
- Unverified email → check the password **first**, then answer `403` with a distinct code so the client offers "resend". A caller without the password learns nothing.
- Brute force → per-account lockout (5 failures, 15 min) **and** a per-IP rate limit. Lockout alone lets an attacker lock a victim out; rate limit alone lets distributed guessing through.
- `Locked`/`Disabled` → generic failure for anonymous callers.
- All time comparisons use server UTC. Tests use `TimeProvider`.

### Tokens and sessions
- Refresh token reused after rotation → theft: revoke the whole `FamilyId`.
- Two parallel refresh calls with the same token look like reuse and log the user out. A **10 s grace window**, counted from the rotation, covers this: a replay inside it is not theft. The server keeps only hashes, so it cannot return the same successor; it issues a sibling token in the same family and leaves the first successor alive. No grace if the family has no live token left (sign-out, earlier theft) or the account is `Locked`/`Disabled`.
- Sign-out revokes the whole **family**, not one row, so the sibling token from a grace-window replay dies too. A rotated token still ends the session. Other families of the user stay alive. It is idempotent: unknown, expired, blank or already revoked tokens are not an error.
- Access token stays valid up to 15 min after sign-out. Accept in v1; v2 adds the `pwdchanged` check for password changes.
- Expired refresh token → `401`, sign in again. A background job deletes old rows.
- JWT signing key comes from configuration or a secret store, never the repo. Support more than one key (`kid`) so rotation does not log everyone out. Pin the algorithm; reject `alg=none`.

### Verification code
- Wrong code → `400`, counts an attempt. Expired or missing → `400`, offer resend.
- Verifying an already verified email → idempotent success, no state change.
- Verification and reset are `POST`, never a `GET` link, so mail scanners cannot consume them.

### Operations
- HTTPS only. Cookie flags `HttpOnly`, `Secure`, `SameSite` if the refresh token is a cookie. CORS limited to known origins.
- Logs never contain passwords, codes, tokens, hashes, or full emails at info level.

## 7. Build order (small commits, tests first)

v1:
1. `User` entity + migration + unique index on `Email` + `EmailNormalizer` helper and tests.
2. Password hasher wrapper + tests.
3. Redis in `docker-compose.yml` + `ICodeStore` (create, verify, attempts, cooldown) + tests.
4. `IEmailSender` (log implementation) + `sign-up` + tests (duplicate, race, case).
5. `verify-email` + `resend-verification`.
6. `sign-in` (lockout, timing) + JWT access token.
7. `RefreshToken` + `refresh` with rotation and reuse detection.
8. `sign-out` + `GET /api/users/me`.
9. `forgot-password`.

v2:
10. `reset-password`.
11. `change-password`.
12. `sign-out-all`.
