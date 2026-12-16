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

- Implemented `ListInstanceIds` on the host gRPC endpoint for Azure Storage. History exporters can page terminal orchestrations by completion time, using the instance ID to break ties. (#3477)

### Bug Fixes

### Breaking Changes

### Dependency Updates
