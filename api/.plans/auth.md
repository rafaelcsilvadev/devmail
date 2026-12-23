# Auth

Status: **agreed**. Feature folders: `src/Auth/` (sign-up, sign-in, password recovery, tokens) and `src/Users/` (the account). Both features read and write the same `Users` table, each through its own service (using `AppDbContext` directly) and with its own business rules. Edge cases are tagged `[?]` (not discussed), `[ok]` (real) or `[x]` (dropped).

This is a portfolio project: the login is deliberately simple and is **not production-grade**.

## 1. Decisions

| # | Decision | Why |
|---|----------|-----|
| A1 | Email + password only. No OAuth, no magic link | Smallest surface |
| A2 | JWT access token only (~30 days), returned in the sign-in response body. No refresh token | Portfolio project; signing in again is acceptable |
| A5 | One user = one account. No organizations, no roles in v1 | Teams change the data model; decide before, not after |
| A7 | Password hashing with ASP.NET `PasswordHasher<T>` (PBKDF2) | No custom crypto, no extra package |
| A12 | No email sending, no verification codes. An account is usable right after sign-up | Portfolio project; a simple login is enough |
| A13 | Password recovery takes `email + newPassword`, with no proof of ownership | Accepted risk: **anyone who knows an email can take over that account**. Do not deploy with real user data |
| A14 | No repository layer. Services use `AppDbContext` directly | `DbContext`/`DbSet` already act as unit of work and repository; a wrapper adds no value here |

## 2. Endpoints

| Method | Route | Purpose |
|--------|-------|---------|
| POST | `/api/auth/sign-up` | Create the account. `201` |
| POST | `/api/auth/recover-password` | Set a new password. `204` |
| POST | `/api/auth/sign-in` | Returns the access token |

Later (own plans): `GET /api/users/me`, change-password, API keys for sending mail, roles, OAuth, account deletion.

## 3. Data

### 3.1 PostgreSQL: `Users`

| Column | Type | Notes |
|--------|------|-------|
| `Id` | uuid | PK |
| `Email` | text | Trimmed and lowercased (invariant) by `EmailNormalizer.Normalize` before saving and on every lookup. **Unique index** |
| `Password` | text | Holds the `PasswordHasher<T>` hash (A7), never the plain password. Never returned, never logged |
| `Name` | text | |
| `CreatedAt` | timestamptz | UTC, from `TimeProvider` (`X5`) |
| `UpdatedAt` | timestamptz null | UTC. Set when the password is recovered |

Auth does not use Redis.

## 4. Configuration

### 4.1 PostgreSQL

| Setting | Value | Why |
|---------|-------|-----|
| Unique index `Users(Email)` | same migration as the `Users` table | The database decides the race in `SU3` |

### 4.2 ASP.NET Core

| Setting | Value | Why |
|---------|-------|-----|
| JWT bearer validation | validate issuer, audience, lifetime and signing key; `ValidAlgorithms` pinned to `HS256` | Rejects `alg=none` and algorithm confusion |
| `ClockSkew` | 30 s (default is 5 min) | Tighter expiry check than the default |
| Signing key | user secrets / environment variable | No key in the repo |
| CORS | explicit origin list | Only known front ends call the API |

## 5. Edge cases (security)

### 5.1 `POST /api/auth/sign-up`

Body: `{ email, password, name }`. Success: `201`.

- `SU1` `[ok]` Email already registered → `409`. It reveals that the account exists; accepted.
- `SU3` `[ok]` Two simultaneous sign-ups, same email → the unique index decides; the violation maps to `409`, never `500`.
- `SU4` `[ok]` `A@x.com` and `a@x.com` → the same account (`EmailNormalizer`).
- `SU5` `[ok]` Email over 254, name over 100 or password over 128 characters → `400` before any hashing.

### 5.2 `POST /api/auth/recover-password`

Body: `{ email, newPassword }`. Success: `204`.

- `RP1` `[ok]` Unknown email → `404`.
- `RP2` `[ok]` Password changed → access tokens already issued stay valid until they expire (30 days). Accepted in v1.
- `RP3` `[ok]` `newPassword` over 128 characters → `400` before hashing.

### 5.3 `POST /api/auth/sign-in`

Body: `{ email, password }`. Success: `200` with the access token.

- `SI1` `[ok]` Unknown email vs wrong password → the same `401`.
- `SI6` `[ok]` Password over 128 characters → `400` before hashing.

### 5.4 Cross-cutting

- `X2` `[ok]` Logs never contain passwords, tokens or hashes.
- `X4` `[ok]` Passwords keep their end spaces (no trim).
- `X5` `[ok]` HTTPS only outside local dev. Time uses server UTC (`TimeProvider`).
