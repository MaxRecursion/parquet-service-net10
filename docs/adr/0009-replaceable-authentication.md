# 0009 · Replaceable authentication

## Context

The demo needs revocable credentials. A client must retain ownership,
read grants and rate limits when its credentials change.

## Decision

[ApiKeys](../../src/ParquetService/Api/Auth.cs) implements `IAuthenticator`.
Look up the SHA-256 digest of `X-API-Key`, debit reads and return a local
`Principal`. Two active slots permit rotation. Keep endpoint authorization
and job queries keyed by local client ID.

## Consequences

A future JWT implementation would replace `ApiKeys` in `Endpoints.RunAsync`
and the `APIKeyHeader` OpenAPI scheme in `Docs.Describe`. Configure a trusted
issuer, audience, allowed algorithms and signing keys from its JWKS.
Verify signature, issuer, audience and time claims before mapping issuer
and subject to the local client. Preserve read charging and limits. Test
expiry, wrong audiences, key rotation and cross-client isolation before
retiring API keys. The current service accepts API keys only.
