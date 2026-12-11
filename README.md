# Library and Billing Integration

A library application with a separate C# billing service. It runs a small business workflow from end to end: borrow a book, return it, calculate a late fee, issue an invoice and record a simulated payment.

## Scope and contribution

What I built:

- **Billing service (C#, ASP.NET Core):** late-fee calculation, invoices, simulated payments, waivers, voids and refunds, an append-only audit trail, monthly reconciliation and XML export, with its own SQLite database.
- **Library application (Python, Flask):** a redesigned UI and a rebuilt database layer.
- **Authentication:** password hashing, server-side sessions, CSRF checks, ownership checks and separate service credentials for each direction.
- **Operations tooling:** Docker Compose deployment with health checks, SQLite snapshots and restore drills, and a CI pipeline that runs the C#, Python and browser tests.

The project started from a Flask library application supplied for a course assignment (CISC 327), and parts of that starter code remain. I developed the work above with Codex assistance and reviewed each change through branches and pull requests.

## Run locally

Prerequisites: Docker with Compose, and OpenSSL. From the project root, create two service credentials only if `.env` does not already exist:

```sh
(umask 077; set -C; printf 'BILLING_API_TOKEN=%s\nLIBRARY_READ_TOKEN=%s\n' "$(openssl rand -hex 32)" "$(openssl rand -hex 32)" > .env)
LIBRARY_DEMO_CLOCK=1 docker compose up --build -d --wait --wait-timeout 120
```

The command explicitly enables the sample-date billing demo; without `LIBRARY_DEMO_CLOCK=1`, `/billing-demo` intentionally returns 404. Normal borrowing and returns remain available.

Open http://127.0.0.1:15050/catalog. Register an ID and a password of at least 10 characters. Open http://127.0.0.1:15050/billing-demo and select **Start sample loan → 3 days late → Return & finalize invoice → Pay in full (demo)**. The policy produces a USD 1.50 invoice for three late calendar days. Payment is simulated; no payment provider or money transfer is involved. A fresh installation uses separate persistent Docker volumes. `docker compose down` stops the services while retaining those volumes.

## Service boundaries

```text
Browser -> Flask member application -> C# ASP.NET Core billing API
                  |                              |
              library.db                 billing.db (invoices/payments)
                                                 |
                                    Internal Flask reader -> library.db (read-only)
```

The Compose reader has its own worker pool, no published port and a read-only volume. It avoids billing callbacks competing for the same Flask workers that are waiting for billing responses. The host-only demo uses the simpler two-process arrangement.

## Review the implementation

| Concern | Implementation |
| --- | --- |
| Calendar-based fee policy | [LateFeeCalculator.cs](billing-server/Library.Billing/LateFeeCalculator.cs) is the only fee calculation: USD 0.50/day, capped at USD 20, Toronto calendar dates. The library server only reports due and return dates. |
| Invoice and payment consistency | [InvoiceStore.cs](billing-server/Library.Billing/InvoiceStore.cs): integer cents in SQLite, unique invoice per loan, UUID payment keys, immediate transactions, conflict rejection |
| Audit trail | [AuditTrail.cs](billing-server/Library.Billing/AuditTrail.cs), [AccessLog.cs](billing-server/Library.Billing/AccessLog.cs): append-only `audit_events` table (SQLite triggers reject edits and deletes). Invoice issue and payment events commit in the same transaction as the change, with the signed-in user passed from the library server. Every read of invoices, payments, reports and the audit trail is logged with caller, request ID and status; reads are buffered so a database lock never blocks them, and a full buffer refuses the read. Administrators view a loan's trail at `GET /billing-service/api/audit/loans/{id}`. |
| Corrections | [InvoiceStore.cs](billing-server/Library.Billing/InvoiceStore.cs) `Adjust`: administrators append a `waiver`, `void` or `refund` with a reason and a UUID key (`POST /billing-service/api/invoices/{id}/adjustments`). Invoice, payment and adjustment rows are never edited or deleted; SQLite triggers enforce it. Voids and waivers apply only before payment, refunds only up to the amount paid, and payments must match the balance after waivers. |
| Integration boundary | [billing_reader.py](library-server/backend/billing_reader.py): restricted read-only service API. Each direction has its own credential: billing presents `LIBRARY_READ_TOKEN` to read loans, and the library presents `BILLING_API_TOKEN` to call billing. The read-only reader never holds the billing credential. An older `.env` with one `BILLING_SERVICE_TOKEN` still works and billing logs a warning. |
| Member access | [auth.py](library-server/backend/auth.py), [csrf.py](library-server/backend/csrf.py): ownership checks from each route's own `patron_id` or `loan_id` argument, deny-by-default for billing paths a member is not listed for, server-side sessions and CSRF checks |
| Deployment | [compose.yaml](compose.yaml): loopback ports, persistent volumes, health checks and bounded logs |
| Recovery | [operations_service.py](scripts/operations_service.py), [restore_drill.py](scripts/restore_drill.py): SQLite snapshots and isolated restore checks |

Passwords are always stored as PBKDF2 hashes. An explicitly enabled, loopback-only local testing mode only relaxes the length rules; it is not enabled in Compose. Plaintext passwords stored by earlier versions are hashed and erased at startup.

## Design decisions

**Billing is a separate service.** Money records have stricter rules than the library catalog: rows are never edited, every change is audited, and amounts must add up. Keeping billing in its own service with its own database means those rules are enforced in one place, and the library application cannot write billing data directly. The library only reports due and return dates; billing reads them through a restricted read-only API. Each direction uses its own credential, so the reader never holds one that can write billing records.

**Amounts are stored as integer cents.** Binary floating point cannot represent values such as 0.10 exactly, so sums of floating-point amounts drift. Integer cents in SQLite make totals, balances and comparisons exact. The service converts to decimal amounts only when it reads them back for a response.

**Payments are idempotent.** The client creates a UUID for each payment attempt and sends it with the request. That UUID is the primary key of the payment row. A retry with the same UUID and the same amount returns the original payment instead of charging again. The same UUID with different details is rejected with HTTP 409. Each invoice also allows only one payment, checked inside an immediate transaction, so two concurrent requests cannot both succeed.

**The fee policy is stored on each invoice.** When an invoice is issued, the policy version, daily rate and maximum fee are saved with it. A later policy change applies only to new invoices. An old invoice keeps showing, and validating payments against, the terms it was issued under.

## Timeout investigation

During a recorded pre-release test, 16 requests at concurrency 4 all returned HTTP 504. The member Flask process had one worker and four threads. Its requests waited for C#, while C# called the same Flask process for loan data. The read-only service in Compose separates those callbacks from the waiting member requests. Repeating the same test after this change returned HTTP 200 for all 16 requests. These are historical local measurements, not a capacity guarantee or a new benchmark of this export.

## Tests

Use Python 3.12 and the .NET 10 SDK:

```sh
python3.12 -m venv .venv
.venv/bin/pip install -r requirements-dev.txt
.venv/bin/playwright install chromium
dotnet test billing-server/tests/Library.Billing.Tests
sh test.sh -q
```

See `library-server/tests/`, `integration-tests/`, and `billing-server/tests/Library.Billing.Tests/` (xUnit; each test uses its own temporary database). Browser tests require Chromium. This export excludes existing databases, keys, backups and local execution environments.

Earlier validation runs of the published repository are recorded in [docs/validation.md](docs/validation.md).

## Limits

Local demonstration only; payments are simulated. The host-only demo does not use the separate reader. Internet deployment requires further authentication and deployment review, TLS and secure cookies. Historical local load tests do not establish production capacity. The remaining course-supplied starter code is not claimed as my own work. The course instructor has permitted this repository to be published. No software license is granted here.

## Monthly reports

The local demo API `GET /billing-service/api/reports/monthly?month=2026-12` returns Toronto calendar-month invoice and payment totals, opening and closing balances, and transaction details grouped by currency. `GET /billing-service/api/reports/invoices.xml` exports versioned invoice XML. The report includes waivers, voids and refunds: closing = opening + billed − discounts − payments + refunds, where a refund counts as both a charge reduction and money returned. These are demo endpoints, not an integration with an accounting system.

## Report access

Only administrator accounts can access the monthly reconciliation and invoice XML through `/billing-service/api/reports/`. A server operator can promote or demote an existing account from `library-server/` with `flask --app backend.app set-user-role LOGIN_ID admin` or `... set-user-role LOGIN_ID member`. New registrations remain members; role changes are available through this local CLI only. The reports are local demo features and do not connect to an accounting product.
