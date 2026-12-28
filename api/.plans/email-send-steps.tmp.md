# Send email: steps (temporary)

Working checklist for `POST /api/emails` and its worker. The rules live in `email.md`. Delete this file once sending is done.

Listing, reading, drafts, deleting and SSE are out of scope here.

- [x] **1. MongoDB connection**: `MongoDB.Driver`, `ConnectionStrings:Mongo`, registration in `Program.cs`.
- [ ] **2. Service**: `EmailJob`, `EmailQueue` (unique index `senderId` + `idempotencyKey`), `EmailService.SendEmail`, `NormalizeEmail` made `internal static`, tests with a fake queue.
  - Done when: a new key returns a new id, a repeated key returns the same id (`EM6`), a repeated key with another body is refused (`EM7`).
- [ ] **3. PostgreSQL tables**: `CreateEmails` migration (`DbSet`s and mapping already exist).
  - Done when: the tables exist.
- [ ] **4. Worker, delivery**: `EmailJobProcessor`, tests on PostgreSQL.
  - Done when: the email is stored as `sent` or `draft` (`EM4`, `EX4`, `CC2`, `CC4`).
- [ ] **5. Worker, notice**: `IEmailNotifier` publishing to `inbox:{userId}` on Redis, tests with a fake.
  - Done when: the notice arrives on the channel, also for a redelivered job.
- [ ] **6. Queue operations**: `CreatedAt` on `EmailJob`, claim oldest first, order check per `emailId`, `done`, retry, `failed`, indexes (`status` + `lockedUntil`, TTL on `completedAt`). Add `Testcontainers.MongoDb` to the tests.
  - Done when: a stuck job returns to the queue and a newer job never passes an older one (`CC3`, `CC6`).
- [ ] **7. Worker, loop**: `EmailWorker` polling the queue.
  - Done when: a queued job is delivered without a manual call.
- [ ] **8. Worker, wake-up**: change stream plus the 30 s sweep. No resume token: the sweep covers what the stream misses.
  - Done when: a new job is delivered without waiting for the sweep.
- [ ] **9. DTO and validator**: 1 to 50 recipients, subject, body, `Idempotency-Key` up to 100 characters.
  - Done when: invalid input is refused (`EM2`, `EM8`).
- [ ] **10. Endpoint** (last): `POST /api/emails`, minimal request record to bind the body, rate limit, `Idempotency-Key` in CORS.
  - Done when: it answers `202 { id }`.

`EmailStreamAsync` comes after these steps.

## Now

Worker design agreed and recorded in `email.md` 3.5. Waiting for the next step to be picked.
