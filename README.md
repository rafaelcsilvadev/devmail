# DevMail

An email simulator: messages only travel between DevMail accounts, and nothing is sent to external providers. ASP.NET Core API with PostgreSQL, MongoDB and Redis. This is a portfolio project, and the login is deliberately simple and **not production-grade**.

## How I used AI

I built this project by pair programming with Claude Code. The AI helped me compare solutions and make decisions, wrote the tests, and wrote code-free documents describing the business rules.

The way we worked changed during the project:

1. **At first**, I wrote the production code by hand.
2. **Later**, I asked the AI to show me the code. I reviewed it, requested changes, and only then let the AI implement it.

Throughout, I tried to defend the AI-generated code as if it were my own. That lets me test how hard it is to maintain and learn something new.

The rules of this partnership are in [`CLAUDE.md`](CLAUDE.md):

- I define the task and its steps, done one at a time.
- Business rules, trade-offs and edge cases can be discussed before any code is written.
- The AI does not create, change or delete production code without naming the file, the change and the reason, and without my approval.
- Every proposed `Program.cs` configuration must be explained.

## Plans before code

Decisions are recorded in [`api/.plans/`](api/.plans/): [`auth.md`](api/.plans/auth.md) and [`email.md`](api/.plans/email.md). Each plan lists decisions with their reasons, endpoints, data, configuration and security edge cases.

## Main decisions

### Authentication

| Decision | Reason |
|---|---|
| Email and password only, no OAuth | Smallest possible surface |
| 30-day JWT, no refresh token | Signing in again is acceptable in a portfolio project |
| No email verification or codes | A simple login is enough |
| No password recovery; changing it requires the current password | The previous design let anyone who knew an email take over the account |
| No repository layer | `DbContext` already plays that role |
| Hashing with `PasswordHasher<T>` | No homemade cryptography |

### Email

| Decision | Reason |
|---|---|
| Queue in MongoDB, data in PostgreSQL | Keeps queue load off PostgreSQL. At the current volume PostgreSQL alone would cope; the choice is also a portfolio goal |
| The request only enqueues and answers `202` | The client is freed quickly |
| Worker woken by a change stream, with a sweep every 30 s | Near-immediate delivery without constant polling |
| If one recipient does not exist, nobody receives the email and it becomes a draft | No partial delivery |
| `Idempotency-Key` header | A retry does not send twice |
| Redis only for pub/sub | Losing a notice loses no data |
| Server-Sent Events for new mail | Listing and waiting are different operations |

### Accepted risks

- Sign-up and sending reveal which accounts exist.
- Changing the password does not invalidate tokens already issued.
- An email appears in "sent" only after the worker processes it.

## Tests

The tests live in `api/DevMail.Tests` and were written by the AI. They cover the services, the endpoints, the queue, the worker and failure flows, such as MongoDB or Redis being down, retries, and the same draft sent twice.
