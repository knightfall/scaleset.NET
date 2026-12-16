# scaleset.NET

[![.NET CI](https://github.com/knightfall/scaleset.NET/actions/workflows/dotnet.yml/badge.svg?branch=main)](https://github.com/knightfall/scaleset.NET/actions/workflows/dotnet.yml)
[![OpenSSF Scorecard](https://api.scorecard.dev/projects/github.com/knightfall/scaleset.NET/badge)](https://scorecard.dev/viewer/?uri=github.com/knightfall/scaleset.NET)
[![NuGet prerelease](https://img.shields.io/nuget/vpre/Knightfall.ScaleSet.Client)](https://www.nuget.org/packages/Knightfall.ScaleSet.Client)
[![GitHub release](https://img.shields.io/github/v/release/knightfall/scaleset.NET?include_prereleases)](https://github.com/knightfall/scaleset.NET/releases)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE)

**scaleset.NET is a .NET-native autoscaler for GitHub Actions self-hosted runners.**
It is built for teams that want to run runners on infrastructure they control
without operating Kubernetes. The controller reads GitHub Runner Scale Set
demand, provisions runners through infrastructure providers, tracks job
activity, and recovers runner state after restarts.

The GitHub client, listener, and runner lifecycle are separate from the compute
provider. This keeps the GitHub integration reusable while allowing the
controller to manage different runner environments.

## Current implementation

The current product includes .NET 10 client and listener libraries, a Docker
runner provider, and a controller service with durable state, shared capacity
planning, health endpoints, and bounded drain-and-preserve shutdown. The
provided container and Compose deployment run the controller without
Kubernetes.

The client supports GitHub.com and GitHub Enterprise Cloud (`*.ghe.com`).
Repository and organization targets accept a GitHub App or a personal access
token (PAT). Enterprise targets use a classic PAT with `manage_runners:enterprise`.
Its protocol baseline is
[`actions/scaleset` at `716908e5`](https://github.com/actions/scaleset/tree/716908e507993947ada4273aecf2361c02e5836c).
It includes HTTP/2 keep-alives, rate-limit classification, configurable retry
budgets, and bounded response snapshots. GitHub Enterprise Server (GHES)
support is planned.

## NuGet quickstart

The `0.1.0-rc.1` release candidate targets .NET 10. Use the same version for
all direct `Knightfall.ScaleSet.*` package references.

| Package | Purpose |
| --- | --- |
| [`Knightfall.ScaleSet.Client`](src/ScaleSet.Client/README.md) | GitHub authentication, scale-set administration, and message sessions |
| [`Knightfall.ScaleSet.Listener`](src/ScaleSet.Listener/README.md) | Polling, handler callbacks, and acknowledgment |
| [`Knightfall.ScaleSet.Hosting`](src/ScaleSet.Hosting/README.md) | Job acquisition, provider contracts, scaling, and durable runner lifecycle |
| [`Knightfall.ScaleSet.Providers.Docker`](src/ScaleSet.Providers.Docker/README.md) | Docker Engine runner provisioning and recovery |

```sh
dotnet add package Knightfall.ScaleSet.Client --version 0.1.0-rc.1
```

Use the [authenticated client quickstart](docs/usage.md) for GitHub API access.
To run the controller in your own .NET host, follow the
[custom provider worker](examples/custom-provider-worker/README.md). The
[component-level worker](examples/dotnet-worker/README.md) shows how to own
individual lifecycle steps. Use the [Docker quickstart](docs/implementation/DOCKER-DEPLOYMENT.md)
to run a job with the supplied [autoscaler](src/ScaleSet.Autoscaler/README.md).

## AWS direction

The product direction is to run the controller in the customer's AWS account,
hosted by Lambda or ECS and authorized with an IAM role. Operators configure
which AWS resources the controller can manage. Runner providers will initially
target ECS tasks and direct EC2 instances; detailed AWS topology, IAM policies,
bootstrap, and deployment design remain to be completed.

Controller hosting and runner compute are separate choices: for example, an
ECS-hosted controller can provision runner tasks in a configured ECS cluster.
GitHub credentials (App or PAT) authorize GitHub API calls; the controller's
IAM role authorizes AWS operations.

The planned deployment uses CDK v2 in TypeScript, Parameter Store for
settings, and Secrets Manager for runtime credential refresh. Operational
settings take effect on restart. The [AWS listener handoff](docs/product/LISTENER-EXTENSIBILITY.md#10-aws-t09-handoff)
records the original candidate packages and integration assumptions.

## Documentation

- [Release candidate notes](docs/releases/0.1.0-rc.1.md)
- [Runtime performance and benchmarks](docs/performance.md)
- [Publishing and provenance verification](docs/releases/PUBLISHING.md)
- [Security policy](SECURITY.md)
- [Usage and credential setup](docs/usage.md)
- [Docker provider](src/ScaleSet.Providers.Docker/README.md)
- [Docker deployment](docs/implementation/DOCKER-DEPLOYMENT.md)

### Engineering references

- [Product decisions and shutdown behavior](docs/product/DECISIONS.md)
- [GitHub protocol contract](docs/product/GITHUB-PROTOCOL.md)
- [Listener checkpoints and recovery](docs/product/LISTENER-EXTENSIBILITY.md)
- [Verification evidence and coverage limits](docs/product/VERIFICATION.md)

## Development

Use the SDK pinned by `global.json` (.NET 10). The solution and release
candidate builds run the centrally pinned Roslynator analyzers. The release
candidate also builds the worker example against the packages it just packed.
Enabled compiler and analyzer warnings are build errors. Roslynator is a
private build dependency of the libraries.

```sh
dotnet restore ScaleSet.slnx --locked-mode
dotnet build ScaleSet.slnx --configuration Release --no-restore
dotnet test --solution ScaleSet.slnx --configuration Release --no-build
```

Tests use xUnit v3 with native Microsoft Testing Platform. Dependencies are
centrally versioned.

The executable provides these commands:

```sh
dotnet run --project src/ScaleSet.Autoscaler -- validate-config
dotnet run --project src/ScaleSet.Autoscaler -- telemetry-smoke
dotnet run --project src/ScaleSet.Autoscaler -- run
```

`validate-config` checks application settings and required telemetry without
GitHub or Docker side effects. `telemetry-smoke` emits logs, traces, and
metrics to the configured OTLP receiver; verify receipt at that receiver. It
does not require GitHub credentials. `run` starts the autoscaler and health
endpoints. See the [Docker deployment guide](docs/implementation/DOCKER-DEPLOYMENT.md#runtime-telemetry)
for telemetry and the [Compose environment example](examples/docker-compose/.env.example)
for configuration.
