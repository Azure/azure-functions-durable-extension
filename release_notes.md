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

### Dependency Updates

- Updated the required host extension to `3.21.0` in worker `1.24.0`.
- Updated `Microsoft.Azure.Functions.Worker.Core` from `2.51.0` to `2.52.0`. (#3574)

## Microsoft.Azure.WebJobs.Extensions.DurableTask

### New Features

- Implemented `ListInstanceIds` on the host gRPC endpoint for Azure Storage. Pages use completion time and instance ID, and later polls reconcile newly visible completions even if their timestamps precede the bookmark. The first query builds a shared index in the task hub's app-lease Blob container. (#3477)

### Bug Fixes

### Breaking Changes

### Dependency Updates
