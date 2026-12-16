# Agent instructions

- Verify external contracts against the version in use and flag unverified assumptions. For GitHub wire changes, check the [pinned protocol](docs/product/GITHUB-PROTOCOL.md) and update the affected fixtures.
- For lifecycle changes, test ownership, durable state and replay after interruption. Acknowledge deliveries only after successful handling. Preserve busy or uncertain runners during shutdown.
- In async tests, use explicit barriers for ordering and a controllable clock for deadlines. Use wall-clock timeouts only to catch hangs.
