# DevMail

## Tests

Write only tests that protect the application. Every test must guard against a case that could harm the app: a security hole, data loss or corruption, a broken business rule, or a regression that users would notice.

- Do not test trivia: getters, DTO shape, claim details, length boundaries, repeated spelling variations, or what a fake in-memory repository does.
- One test per rule. Do not restate the same rule in many ways.
- Prefer real dependencies (PostgreSQL, Redis) and HTTP-level tests over fakes when the risk lives there.
- Before adding a test, ask: "What bad thing happens if this test is missing?" If there is no clear answer, do not write it.
