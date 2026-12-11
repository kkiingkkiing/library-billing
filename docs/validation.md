# Validation records

Historical validation runs of the published repository. These are records of what was checked at the time, not a statement about the current commit. Current test instructions are in the [README](../README.md#tests).

## Export validation (2026-11-30)

The exported copy passed 23 Python tests with the existing local Python 3.9 environment. Three browser tests could not start because the required Playwright Chromium binary was absent; one test was deselected by the filter. The standalone C# check suite and full browser suite were not rerun in that pass. A subsequent clean-clone Docker validation is recorded below.

## Clean-clone Docker validation (2026-11-30)

Downloaded the published repository into a fresh directory and used separate Compose project volumes, image tags and loopback ports. The library was started and checked **before** starting the reader and billing services.

- Library alone: 10 checks passed, including catalog/health, fresh user storage, password hashing, registration/login, borrowing/returning and inventory decrement/restoration. The database includes a built-in sample loan, so checks scope new loan records to the test member.
- Billing after the library: six HTTP checks passed for the sample page, sample loan, three-day USD 1.50 fee, invoice creation, simulated payment and retry.
- A separate read-only database check confirmed exactly one invoice and one payment, both 150 cents, after the repeated payment request.
- All three services reported healthy.

This run found that the documented sample page returned 404 because the demo-date feature was disabled. Compose now accepts `LIBRARY_DEMO_CLOCK` (default `0`); the quick-start command above explicitly sets it to `1`. The billing flow passed after this configuration correction. Application source was unchanged. These are HTTP and database smoke checks, not visual browser validation or a capacity benchmark.
