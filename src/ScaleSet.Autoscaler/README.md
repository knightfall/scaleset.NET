# ScaleSet.Autoscaler

This .NET 10 executable composes the Client, Listener, Hosting, and Docker
provider into a controller. Build the repository image and use the
[Docker quickstart](../../docs/implementation/DOCKER-DEPLOYMENT.md) to run it.

The application reads `SCALESET__*` settings. At startup it resolves each
scale set, loads durable state, and reconciles Docker inventory before it
opens the GitHub message sessions. A shared capacity coordinator limits
runner count, CPU, memory, and concurrent creation. On shutdown the controller
stops admissions, drains known work within the configured deadline, and
preserves unfinished runners for recovery.

`validate-config` checks local settings. `telemetry-smoke` sends sample logs,
metrics, and traces to the configured collector. `run` starts the controller
and exposes `/health/live`, `/health/ready`, and `/health/listeners`.
Readiness reports inventory initialization. The listener endpoint returns
`200` once all scale sets have completed a successful poll on their current
listener and `503` during startup, listener recovery, or shutdown. Its JSON
includes each local scale-set key, connectivity, and its last successful poll
time. An empty poll confirms connectivity. Custom runtimes can report their
status through `IScaleSetListenerHealthSource`. See the
[Compose environment example](../../examples/docker-compose/.env.example).
