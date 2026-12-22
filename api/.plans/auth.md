# Auth

Status: **agreed**. Feature folders: `src/Auth/` (sign-up, sign-in, password recovery, tokens) and `src/Users/` (the account). Both features read and write the same `User` table, each through its own repository and with its own business rules. Edge cases are tagged `[?]` (not discussed), `[ok]` (real) or `[x]` (dropped).

This is a portfolio project: the login is deliberately simple and is **not production-grade**.

## 1. Decisions

| # | Decision | Why |
|---|----------|-----|
| A1 | Email + password only. No OAuth, no magic link | Smallest surface |
| A2 | JWT access token (~15 min) + opaque refresh token (~30 days) | Chosen by the user |
| A3 | Refresh token lives in **PostgreSQL**, stored as a SHA-256 hash | Durable, revocable, a DB leak gives no usable token |
| A5 | One user = one account. No organizations, no roles in v1 | Teams change the data model; decide before, not after |
| A7 | Password hashing with ASP.NET `PasswordHasher<T>` (PBKDF2) | No custom crypto, no extra package |
| A9 | Refresh token travels in an `HttpOnly` cookie only | A script cannot read the cookie, so XSS cannot steal the token |
| A12 | No email sending, no verification codes. An account is usable right after sign-up | Portfolio project; a simple login is enough |
| A13 | Password recovery takes `email + newPassword`, with no proof of ownership | Accepted risk: **anyone who knows an email can take over that account**. Do not deploy with real user data |

## 2. Endpoints

| Method | Route | Purpose |
|--------|-------|---------|
| POST | `/api/auth/sign-up` | Create the account. `201` |
| POST | `/api/auth/recover-password` | Set a new password. `204` |
| POST | `/api/auth/sign-in` | Returns the access token and sets the refresh cookie |
| POST | `/api/auth/refresh` | Rotates the refresh token |
| POST | `/api/auth/sign-out` | Revokes the whole session (the token's family). Always `204` |

Later (own plans): `GET /api/users/me`, change-password, sign-out-all, API keys for sending mail, roles, OAuth, account deletion.

## 3. Data

### 3.1 PostgreSQL: `User`

| Column | Type | Notes |
|--------|------|-------|
| `Id` | uuid | PK |
| `Email` | text | Trimmed and lowercased (invariant) by `EmailNormalizer.Normalize` before saving and on every lookup. **Unique index** |
| `PasswordHash` | text | Never returned, never logged |
| `DisplayName` | text | |
| `PasswordChangedAt` | timestamptz null | |
| `CreatedAt` / `UpdatedAt` | timestamptz | UTC always |

### 3.2 PostgreSQL: `RefreshToken`

| Column | Type | Notes |
|--------|------|-------|
| `Id` | uuid | PK |
| `UserId` | uuid | FK, index |
| `FamilyId` | uuid | All tokens from one sign-in share it. Goes in the JWT as `sid` |
| `TokenHash` | text | SHA-256 of the random token. Unique index |
| `CreatedAt`, `ExpiresAt` | timestamptz | |
| `RevokedAt` | timestamptz null | |
| `ReplacedByTokenId` | uuid null | Rotation chain |

Auth does not use Redis.

## 4. Configuration

### 4.1 PostgreSQL

| Setting | Value | Why |
|---------|-------|-----|
| Unique index `User(Email)` | same migration as the `User` table | The database decides the race in `SU3` |
| Unique index `RefreshToken(TokenHash)`; indexes on `UserId` and `FamilyId` | required | Lookup on refresh, sign-out and recovery |
| Refresh rotation | one transaction, `UPDATE ... WHERE RevokedAt IS NULL` | Two parallel refresh calls cannot rotate the same row (`RF5`) |

### 4.2 ASP.NET Core

| Setting | Value | Why |
|---------|-------|-----|
| JWT bearer validation | validate issuer, audience, lifetime and signing key; `ValidAlgorithms` pinned to `HS256` | Rejects `alg=none` and algorithm confusion |
| `ClockSkew` | 30 s (default is 5 min) | The default stretches the 15 min access token to 20 min |
| Signing key | user secrets / environment variable | No key in the repo |
| Refresh cookie | `HttpOnly`, `Secure`, `SameSite=Strict`, path `/api/auth` | Script cannot read it, sent only to the auth routes |
| CORS | explicit origin list, with credentials | The cookie does not work with a wildcard |

## 5. Edge cases (security)

### 5.1 `POST /api/auth/sign-up`

Body: `{ email, password, displayName }`. Success: `201`.

- `SU1` `[ok]` Email already registered → `409`. It reveals that the account exists; accepted.
- `SU3` `[ok]` Two simultaneous sign-ups, same email → the unique index decides; the violation maps to `409`, never `500`.
- `SU4` `[ok]` `A@x.com` and `a@x.com` → the same account (`EmailNormalizer`).
- `SU5` `[ok]` Email over 254, display name over 100 or password over 128 characters → `400` before any hashing.

### 5.2 `POST /api/auth/recover-password`

Body: `{ email, newPassword }`. Success: `204`.

- `RP1` `[ok]` Unknown email → `404`.
- `RP2` `[ok]` Password changed → every refresh token of that user is revoked. Access tokens stay valid until they expire (15 min).
- `RP3` `[ok]` `newPassword` over 128 characters → `400` before hashing.

### 5.3 `POST /api/auth/sign-in`

Body: `{ email, password }`. Success: access token + refresh cookie.

- `SI1` `[ok]` Unknown email vs wrong password → the same `401`.
- `SI6` `[ok]` Password over 128 characters → `400` before hashing.
- `SI7` `[ok]` Each sign-in opens a new token family.

### 5.4 `POST /api/auth/refresh`

Cookie: the refresh token. Success: new access token + refresh cookie.

- `RF1` `[ok]` Unknown, blank, expired or revoked token → `401`, no detail.
- `RF2` `[ok]` Rotated token used again after the grace window → revoke the whole family (theft).
- `RF3` `[ok]` Replay within 10 s of the rotation → issue a sibling token in the same family, no revoke. Never when the family is dead.
- `RF5` `[ok]` Two refresh calls at once with a live token → exactly one rotation wins, the other falls under `RF3`.

### 5.5 `POST /api/auth/sign-out`

Cookie: the refresh token. Always `204`.

- `SO1` `[ok]` Unknown, expired, blank or already revoked token → still `204`.
- `SO2` `[ok]` A rotated (old) token still ends the session: the whole family is revoked. Other families of the user stay alive.
- `SO3` `[ok]` The family comes from the token hash only, never from a request field.
- `SO4` `[ok]` Access token stays valid up to its lifetime (15 min). Accepted in v1.

### 5.6 Cross-cutting

- `X2` `[ok]` Logs never contain passwords, tokens or hashes.
- `X4` `[ok]` Passwords keep their end spaces (no trim).
- `X5` `[ok]` HTTPS only outside local dev. Time uses server UTC (`TimeProvider`).
