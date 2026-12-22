# Aven Client

A Minecraft launcher for Minecraft 1.21.11 with Fabric, built on .NET 10.

## Solution structure

- `src/AvenClient.Core` — contracts, domain models, business logic (presentation-independent)
- `src/AvenClient.Infrastructure` — disk, HTTP, downloads, logging, storage implementations
- `src/AvenClient.Console` — console UI, menus, Program.cs (presentation layer)
- `tests/AvenClient.Tests` — unit tests (no network)
- `tests/AvenClient.ModrinthTests` — network-dependent mod/source tests
- `tests/AvenClient.IntegrationTests` — end-to-end flows in `test-output/`
- `tests/TestData` — fixtures
- `test-output/` — test downloads, instances, java, logs (test-only)

## Architecture

Layered, presentation-independent design:
`Console -> Infrastructure -> Core`. Core never references Console or Infrastructure.

Initial instance: **Main** (Minecraft 1.21.11 + Fabric).