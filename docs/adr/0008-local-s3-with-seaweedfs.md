# 0008 · Local S3 with SeaweedFS

## Context

A laptop demo needs persistent object storage and real multipart uploads,
including aborts and listings.

## Decision

Use SeaweedFS `weed mini` with unused gateways disabled in
[Compose](../../compose.yaml) and [kind](../../deploy/local/seaweedfs.yaml).
[Storage.Open](../../src/ParquetService/Storage.cs) configures AWSSDK.S3 for
path-style requests, an explicit region and SDK checksums when required.
The application computes its own SHA-256 while streaming.

## Consequences

The same S3 operations run in both demos. Compose exposes S3 on
`127.0.0.1:38333`. The local service uses demo credentials and a single
storage instance. Production durability, credentials and provider behavior
need separate validation.
