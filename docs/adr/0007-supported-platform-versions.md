# 0007 · Supported platform versions

## Context

The original selection favored RabbitMQ 4.4's longer support window
over 4.3 and kept Kubernetes within KEDA 2.21's tested range. The port
also needs a consistent SDK and native DuckDB assets on both Linux
architectures.

## Decision

Keep RabbitMQ 4.4.2, kind v0.33.0 with [Kubernetes v1.36.4](../../deploy/local/kind.yaml),
kubectl v1.36.8, Helm v4.3.3 and KEDA 2.21.2. Defer Kubernetes 1.37.
Pin SDK 10.0.405 and ASP.NET Core 10.0.16 in the [Dockerfile](../../Dockerfile).
Publish for the target architecture from the build platform. Use locked
NuGet restores and [central package versions](../../Directory.Packages.props).

## Consequences

A new default in kind or a rebuilt base tag cannot silently change the
selected images. Recheck broker support, scaler compatibility, image digests,
tool checksums and native conversion on each architecture when upgrading.
