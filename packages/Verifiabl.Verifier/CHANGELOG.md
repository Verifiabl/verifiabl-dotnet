# Changelog

All notable changes to this package are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project aims to
follow [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.1.0-rc.6] - 2026-12-21

### Changed

- `Verifiabl.Verifier.Extraction` embeds
  [verifiabl-extraction v0.1.1](https://github.com/Verifiabl/verifiabl-extraction/releases/tag/v0.1.1).
  It is rebuilt on updated dependencies; extraction behaves the same.
- The `tokenUrl` of `ClientCredentials` also accepts `token.verifiabl.io`,
  `token.sandbox.verifiabl.io` and `token.staging.verifiabl.io`. The default
  token URL is unchanged.

### Security

- On .NET Framework, `Verifiabl.Verifier` depends on `System.Text.Json`
  11.0.1, which fixes [GHSA-jhxf-6qff-p2jg](https://github.com/advisories/GHSA-jhxf-6qff-p2jg).
- `Verifiabl.Verifier.Extraction` ships Wasmtime 48.0.12, with the fixes in
  [48.0.12](https://github.com/bytecodealliance/wasmtime/releases/tag/v48.0.12).

## [0.1.0-rc.5] - 2026-12-09

The same packages as 0.1.0-rc.4, which was not published to NuGet because its
release build failed a test. Upgrading from 0.1.0-rc.3 gives the changes listed
under 0.1.0-rc.4.

## [0.1.0-rc.4] - 2026-12-09

### Changed

- The client retries the OAuth token request on 408, 429, 5xx and network
  faults. These retries count against `MaxRetries` and `Timeout`. After the
  retries, `VerifierAuthException.IsRetryable` is true for a transient token
  failure.
- A fault while the client reads the token response throws
  `VerifierAuthException`. Before, it threw `VerifierTransportException`.
- If a token response is not a usable token, the client throws a
  non-retryable `VerifierAuthException`. Its `Status` is the response status,
  for example 200.
- The `tokenUrl` of `VerifierAuth.ClientCredentials` accepts
  `auth.staging.verifiabl.io`, and `*.localhost` names for development.
- In `Verifiabl.Verifier.Extraction`, the `byte[]` overloads of `ReadAsync`,
  `VerifyPdfAsync` and `VerifyImageAsync` do not copy the array while they
  wait for a decode slot. Do not change the array until the call returns.

### Fixed

- If the token endpoint does not respond, concurrent calls share one token
  request, which stops after 10 seconds.
- The client reads a response with a charset that .NET does not support as
  UTF-8. Before, the call failed.
- `VerifierBaseUrl` and the `tokenUrl` of `VerifierAuth.ClientCredentials`
  reject a URL that contains credentials (`https://user:pass@…`), with
  `ArgumentException`. Before, the credentials could appear in requests and
  errors.
- The client rejects a token response whose `access_token` is not visible
  ASCII, with `VerifierAuthException`. Before, the client put it in a header,
  and the header error could contain the token.
- A 2xx response that is not valid JSON throws `VerifierTransportException`
  with no `InnerException`. Before, the inner exception could contain part of
  the response body.

### Security

- `Verifiabl.Verifier.Extraction` ships Wasmtime 48.0.11, with the fixes in
  [48.0.9](https://github.com/bytecodealliance/wasmtime/releases/tag/v48.0.9),
  [48.0.10](https://github.com/bytecodealliance/wasmtime/releases/tag/v48.0.10)
  and [48.0.11](https://github.com/bytecodealliance/wasmtime/releases/tag/v48.0.11).

## [0.1.0-rc.3] - 2026-11-13

Third release candidate of the verifier SDK. It is the first release of
`Verifiabl.Verifier.Extraction`, which embeds
[verifiabl-extraction v0.1.0](https://github.com/Verifiabl/verifiabl-extraction/releases/tag/v0.1.0).
The API and behaviour of `Verifiabl.Verifier` do not change; its README is
reorganised.

### Added

- `Verifiabl.Verifier.Extraction`, an optional add-on, finds the Verifiabl
  payload in a document and verifies it through `IVerifierClient.VerifyAsync`.
  It versions with `Verifiabl.Verifier`, which stays managed code only.
  - `VerifyPdfAsync`, in `Verifiabl.Verifier.Extraction.Pdf`, verifies a
    payslip PDF's XMP metadata payload, and renders its pages to read a QR
    code only when there is no metadata payload, so a code drawn as vector
    shapes is found.
  - `VerifyImageAsync`, in `Verifiabl.Verifier.Extraction.Images`, verifies
    the QR code in a PNG, JPEG or WebP file.
  - `QrPayloadReader` reads the QR code in pixels an application decoded
    itself, with the reader that reads image files, so a code reads the same
    from a file and from its pixels.
  - File size, page, pixel and memory limits and a time budget bound work on
    untrusted files. Each verify method takes an optional `idempotencyKey`, so
    a verification can be retried with its failure's key.
  - Files and pixels are read in a WebAssembly module that imports nothing,
    run by Wasmtime: PDFium renders PDFs and ZXing-C++ reads QR codes, with no
    access to files, the network or the host process. The time budget stops a
    read within about 50 milliseconds. The package includes Wasmtime's native
    libraries from its 48 long-term-support releases, and the licences of
    Wasmtime and of the code in the module. `extraction-release.json` in the
    package names the extraction release that the module came from, and its
    SHA-256. The sandbox uses Wasmtime's
    explicit checks instead of signal handlers, so it adds no process-wide
    signal or exception handlers, and a damaged file cannot end a Windows
    process that enforces hardware shadow stacks.

## [0.1.0-rc.2] - 2026-11-10

Second release candidate of the verifier SDK. It follows the API's verify
error contract and sends an `Idempotency-Key`, so retries are charged once.

### Changed

- `RequestId` on results and exceptions reads only the `X-Request-Id` header,
  which the API sends on every response. After retries it is the last
  attempt's. Token-endpoint failures no longer carry one: that endpoint is not
  a Verifiabl API service.
- **Breaking:** `IVerifierClient.VerifyAsync` takes a `VerificationRequest`, so
  per-verification fields, such as `IdempotencyKey`, do not change the
  interface. `VerifyAsync(string)` is removed: each call made a new request
  with a new key, so retrying it could charge a completed verification again.
  Build a `VerificationRequest` and send the same instance to retry.
- A retry whose `Retry-After` or backoff would outlast `Timeout` is skipped. The
  call fails with the last response and its `RetryAfter` instead of a timeout.
- The User-Agent reports the full package version, including prerelease labels.
- **Breaking:** errors follow the API's verify error contract. `NOT_VERIFIED`
  (`VerifierErrorCodes.NotVerified`) is the only `VerifierRejectedException`,
  including local empty or over-long text. `VALIDATION_FAILED`,
  `PAYLOAD_TOO_LARGE` and `UNSUPPORTED_MEDIA_TYPE` are non-retryable
  `VerifierServiceException`s. `DecryptionFailed`, `VerifiablReferenceNotFound`
  and `KeyVersionUnavailable`, which verification no longer returns, and
  `VerifierRejectedException.FieldErrors` are removed.

### Added

- `VerificationRequest.IdempotencyKey`. Each request gets a new key. Every
  attempt sends it in the `Idempotency-Key` header, including automatic retries
  and a second send of the same request. Verifiabl charges a retried
  verification once. To retry from a new request, set the property to a saved
  key. `VerificationResult.IdempotencyKey` and `VerifierException.IdempotencyKey`
  return the key. Store it with your decision.
- `VerifierErrorCodes.IdempotencyKeyReused`: the key was used for a different
  payslip, or first used more than 1 hour ago. It is a non-retryable
  `VerifierServiceException`.
- `PayloadExtractionException` and `PayloadExtractionFailure`, the failure
  extraction packages throw when no single payload can be read. It derives from
  `VerifierException`, so one catch covers extraction and verification.
- `VerificationResult.RequestId`, so Verifiabl support can find a verification.
- `VerifiablPayloadText` recognises Verifiabl payload text, with no
  third-party dependency, for integrators who extract payloads with their own
  PDF or QR libraries.

## [0.1.0-rc.1] - 2026-10-28

First release candidate of the verifier SDK.

### Added

- `VerifierClient.VerifyAsync` verifies a payslip from its QR code text through
  `POST /v1/verifications/payload`, with OAuth client credentials, token reuse,
  retries and a per-call deadline.
- Structured results preserve unknown schemas and decimal strings. Public
  result and exception constructors support consumer fakes.
- Failures are typed by what to do next. `VerifierRejectedException` reports a
  barcode that failed verification, including empty or over-long text.
  `VerifierAuthException` covers token failures and API 401 or 403 responses,
  and `VerifierServiceException` other Verifiabl errors.
  `VerifierException.IsRetryable` says whether a failed call may succeed later.
- Common request IDs and server Retry-After delays support application recovery.
  Malformed verification responses retain HTTP status and request IDs without
  exposing response bodies.
- Public exception constructors take only defining values; request IDs, retry
  delays, statuses and field errors are init-only properties, so adding
  diagnostics later does not change constructor signatures.
  `VerifierClient.MaxBarcodeLength` is read-only rather than constant.
- Application-owned lender mapping runs after verification. PDF/image
  extraction is reserved for optional follow-up packages.
