# Release Notes

## Release package versions

| Package | Version |
|---|---|
| `Microsoft.Azure.WebJobs.Extensions.DurableTask` | `3.21.0` |
| `Microsoft.Azure.Functions.Worker.Extensions.DurableTask` | `1.24.0` |

## Microsoft.Azure.Functions.Worker.Extensions.DurableTask

### New Features

### Bug Fixes

### Breaking Changes

- .NET isolated management URLs now honor `extensions.durableTask.httpSettings.useForwardedHost`. When the setting is omitted or `false`, links use the request's scheme and authority. Apps behind a trusted proxy that rely on forwarded URLs should set it to `true` in `host.json` and use a host extension version that passes the setting to the worker.

### Dependency Updates

- Updated the required host extension to `3.21.0` in worker `1.24.0`.
- Updated `Microsoft.Azure.Functions.Worker.Core` from `2.51.0` to `2.52.0`. (#3574)

## Microsoft.Azure.WebJobs.Extensions.DurableTask

### New Features

- Set `extensions.durableTask.httpSettings.allowAutomaticCookies` to `false` in `host.json` to stop the built-in Durable HTTP handler from storing and reusing response cookies. The default (`true`) preserves existing behavior. Explicit `Cookie` headers and returned `Set-Cookie` headers still work; apps that opt out and depend on downstream session or affinity cookies must manage them explicitly. Custom HTTP handlers are unaffected.

### Bug Fixes

- Verify `ResponseMessage.GetResult<T>` resolves an `Exception` type before deserializing entity error responses.

### Breaking Changes

- Orchestration start, restart, and raise-event APIs across HTTP, gRPC, `DurableClient`, and `DurableEntityContext` now reject leading-`@` instance IDs and orchestration names (reserved for Durable Entities), and HTTP/gRPC start requests reject invalid characters and instance IDs exceeding 256 characters. Existing in-flight orchestrations with a leading-`@` ID will no longer receive external events after upgrading and may remain waiting indefinitely; let affected workflows finish or migrate them to valid IDs before upgrading (changing an event sender's ID does not rename an existing instance). Non-leading `@` IDs (such as `order@42`), entity client APIs, and `CleanEntityStorageAsync` are unaffected.

### Dependency Updates
