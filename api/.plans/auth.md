# Auth

Status: **agreed** (implemented). Feature folder: `src/Auth/` (endpoints, service, DTOs with validators, `JWT/`). It owns sign-up, sign-in, password change, account deletion and access tokens. The account entity lives in `src/Users/`, the `DbContext` in `src/Data/`.

This is a portfolio project: the login is deliberately simple and is **not production-grade**.

Edge cases are tagged `[?]` (not discussed), `[ok]` (real) or `[x]` (dropped).

## 1. Decisions

| # | Decision | Why |
|---|----------|-----|
| A1 | Email + password only. No OAuth, no magic link | Smallest surface |
| A2 | JWT access token only (30 days), returned in the sign-in response body. Claims: `sub` (user id), `email`. No refresh token | Portfolio project; signing in again is acceptable |
| A5 | One user = one account. No organizations, no roles in v1 | Teams change the data model; decide before, not after |
| A7 | Password hashing with ASP.NET `PasswordHasher<T>` (PBKDF2) | No custom crypto, no extra package |
| A12 | No email sending, no verification codes. An account is usable right after sign-up | Portfolio project; a simple login is enough |
| A14 | No repository layer. `AuthService` uses `AppDbContext` directly | `DbContext`/`DbSet` already act as unit of work and repository; a wrapper adds no value here |
| A15 | No password recovery. A signed-in user changes the password by sending the current one. Replaces `A13` (`email + newPassword` with no proof of ownership) | `A13` let anyone who knew an email take over the account. Accepted cost: a forgotten password cannot be recovered |
| A16 | The signed-in account is identified only by the token `sub`, never by a request field | A user cannot act on another account |
| A17 | Account deletion is a hard delete of the `Users` row and requires the current password | Nothing else references the user in v1; a stolen token alone cannot delete the account |
| A18 | Input is validated with FluentValidation in the endpoint, before the service runs | Bad input never reaches hashing or the database |
| A19 | The service signals `401` / `409` by throwing `ValidationException` with the status code as message; the endpoint maps it | Kept simple for this size of project |

## 2. Endpoints

All routes are under `/api/auth`. Every endpoint answers `400` on an invalid body.

| Method | Route | Auth | Purpose |
|--------|-------|------|---------|
| POST | `/api/auth/signUp` | none | Create the account. `201`, empty body. `409` on a registered email, `429` |
| POST | `/api/auth/signIn` | none | `200` with `{ accessToken, user: { email, name } }`. `401` on bad credentials, `429` |
| POST | `/api/auth/changePassword` | bearer | Replace the password. `200`. `401`, `429` |
| DELETE | `/api/auth/delete` | bearer | Delete the signed-in account. Body `{ password }`. `200`. `401`, `429` |

Later (own plans): `GET /api/users/me`, password recovery with proof of ownership, API keys for sending mail, roles, OAuth.

## 3. Data

### 3.1 PostgreSQL: `Users`

| Column | Type | Notes |
|--------|------|-------|
| `Id` | uuid | PK |
| `Email` | text | Trimmed and lowercased (invariant) by `AuthService.NormalizeEmail` before saving and on every lookup. **Unique index** |
| `Password` | text | Holds the `PasswordHasher<T>` hash (`A7`), never the plain password. Never returned, never logged |
| `Name` | text | Stored as sent |
| `CreatedAt` | timestamptz | UTC, `DateTime.UtcNow` (entity default) |
| `UpdatedAt` | timestamptz null | UTC. Set when the password is changed |

Input limits (validators): email valid and at most 50; password and new password 8 to 50; name 1 to 50, not blank. Email and name reject `NUL`.

Auth does not use Redis.

## 4. Configuration

### 4.1 PostgreSQL

| Setting | Value | Why |
|---------|-------|-----|
| `ConnectionStrings:Default` | required; startup fails without it | No silent fallback to another database |
| Unique index `Users(Email)` | declared in `AppDbContext.OnModelCreating`, created by `CreateUsers` | The database decides the race in `SU3` |
| EF migration | `CreateUsers` in `src/Data/Migrations/`; applied with `dotnet ef database update`. Tests run it (`Migrate`) on a temporary PostgreSQL container | Without it a real database has no `Users` table and no unique index; testing it catches a broken migration |

### 4.2 JWT bearer

| Setting | Value | Why |
|---------|-------|-----|
| Validation | issuer, audience, lifetime and signing key; `ValidAlgorithms` pinned to `HS256` | Rejects `alg=none` and algorithm confusion |
| `ClockSkew` | 30 s (default is 5 min) | Tighter expiry check than the default |
| `Jwt:Issuer`, `Jwt:Audience` | `devmail` (`appsettings.json`) | A token from another service is rejected |
| `Jwt:Key` | 32 bytes or more; startup fails otherwise. Development uses the key in `appsettings.Development.json` (accepted). Production must set its own key (`Jwt__Key` environment variable or secret store), never the development one | A key in the repo lets anyone who reads it forge tokens |

### 4.3 ASP.NET Core

| Setting | Value | Why |
|---------|-------|-----|
| Rate limiter | fixed window of 15 min, no queue, `429`. `signIn` 10 and `signUp` 5 per client IP; `changePassword` 5 and `deleteUser` 5 per user id. In memory, per instance | Without it passwords can be guessed and accounts mass created. Behind a proxy, `ForwardedHeaders` must be configured, or every client shares one IP |
| Middleware order | `UseHttpsRedirection` → `UseCors` → `UseAuthentication` → `UseAuthorization` → `UseRateLimiter` | Preflight is answered before authentication, `401` and `429` stay readable by the front end, and the limiter has the user id |
| Exception handler + `ProblemDetails` | `500` with no internal detail; `BadHttpRequestException` keeps its own status | No stack trace or database message in responses; malformed JSON stays `400` |
| `UseHttpsRedirection`, `UseHsts` | redirection on; HSTS outside development (default max-age 30 days, skips `localhost`). Behind a TLS proxy, configure `ForwardedHeaders` or HSTS on the proxy | Credentials and tokens do not travel in clear text |
| CORS | default policy: origins from `Cors:AllowedOrigins` (development: `http://localhost:5173`), methods `GET`, `POST`, `DELETE`, headers `Authorization`, `Content-Type` | Only known front ends call the API from a browser. With no configured origin, none is allowed |
| Request body size limit | Kestrel `MaxRequestBodySize` 16 KB (default is about 30 MB); above it `413`. Not covered by tests (the test server is not Kestrel) | Large bodies are rejected before being read and parsed. A future route with attachments needs its own limit |

## 5. Edge cases

Security only.

### 5.1 `POST /api/auth/signUp`

Body: `{ email, password, name }`. Success: `201`.

- `SU1` `[ok]` Email already registered → `409`. It reveals that the account exists; accepted.
- `SU3` `[ok]` Two simultaneous sign-ups, same email → the unique index decides; the violation maps to `409`, never `500`.
- `SU4` `[ok]` `A@x.com` and `  a@x.com ` → the same account.
- `SU5` `[ok]` Email over 50, name over 50 or password over 50 characters → `400` before any hashing.
- `SU6` `[ok]` `NUL` in email or name → `400`; PostgreSQL text cannot hold it, so it must never become a `500`.
- `SU7` `[ok]` Mass sign-up (account spam, CPU spent on hashing) → `429` on the sixth attempt from one IP within 15 min.

### 5.2 `POST /api/auth/signIn`

Body: `{ email, password }`. Success: `200` with the access token.

- `SI1` `[ok]` Unknown email vs wrong password → the same `401`, same body.
- `SI6` `[ok]` Password over 50 characters → `400` before hashing.
- `SI7` `[ok]` Password brute force or credential stuffing → `429` on the eleventh attempt from one IP within 15 min.
- `SI8` `[ok]` Unknown email answers faster than wrong password (no hash is verified) → timing reveals which emails exist. Accepted: `SU1` already reveals it, and the password is still needed to get in.

### 5.3 `POST /api/auth/changePassword`

Body: `{ password, newPassword }` (`password` is the current one). Success: `200`.

- `CP1` `[ok]` No token or invalid token → `401`, nothing changes.
- `CP2` `[ok]` Wrong current password → `401`, password and `UpdatedAt` unchanged.
- `CP3` `[ok]` Another account's email or password in the body → ignored account-wise; the token `sub` decides (`A16`). `401` unless the password is the caller's own.
- `CP4` `[ok]` Valid token of a deleted account → `401`, nothing is created.
- `CP5` `[ok]` Sixth attempt within 15 min → `429` for that user only.
- `CP6` `[ok]` `newPassword` or `password` outside 8 to 50 characters → `400` before hashing.
- `CP7` `[ok]` Password changed → access tokens already issued stay valid until they expire (30 days). Accepted in v1.

### 5.4 `DELETE /api/auth/delete`

Body: `{ password }` (8 to 50 characters). Success: `200`.

- `DA1` `[ok]` No token or invalid token → `401`, nothing is deleted.
- `DA2` `[ok]` Only the account in the token `sub` is deleted.
- `DA3` `[ok]` Token of an already deleted account → `401`.
- `DA4` `[ok]` A stolen token tries to delete the account → the current password is required (`401` if wrong, `400` outside the limits), and the sixth attempt within 15 min gets `429` for that user only.

### 5.5 Cross-cutting

- `X2` `[ok]` Logs never contain passwords, tokens or hashes.
- `X4` `[ok]` Passwords keep their end spaces (no trim).
- `X5` `[ok]` HTTPS only outside local dev. Time is server UTC.
- `X6` `[ok]` Unexpected failure (for example the database is down) → `500` with no internal detail.
