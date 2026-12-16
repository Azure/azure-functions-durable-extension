// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Blobs.Specialized;
using DurableTask.AzureStorage;
using DurableTask.AzureStorage.Tracking;
using DurableTask.Core;
using DurableTask.Core.Entities;
using Microsoft.Azure.WebJobs.Extensions.DurableTask.Grpc;
using Microsoft.Azure.WebJobs.Extensions.DurableTask.Storage;
using Microsoft.Azure.WebJobs.Host.Scale;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using AzureStorage = DurableTask.AzureStorage;
using DTCore = DurableTask.Core;

namespace Microsoft.Azure.WebJobs.Extensions.DurableTask
{
    /// <summary>
    /// The Azure Storage implementation of additional methods not required by IOrchestrationService.
    /// </summary>
    internal class AzureStorageDurabilityProvider : DurabilityProvider
    {
        private readonly AzureStorageOrchestrationService serviceClient;
        private readonly Lazy<AzureStorageCompletionIndex> completionIndex;
        private readonly IStorageServiceClientProviderFactory clientProviderFactory;
        private readonly string connectionName;
        private readonly JObject storageOptionsJson;
        private readonly ILogger logger;

        private readonly object initLock = new object();

        private DurableTaskMetricsProvider singletonDurableTaskMetricsProvider;

        internal AzureStorageDurabilityProvider(
            AzureStorageOrchestrationServiceSettings settings,
            IStorageServiceClientProviderFactory clientProviderFactory,
            string connectionName,
            AzureStorageOptions options,
            ILogger logger)
            : this(new AzureStorageOrchestrationService(settings), clientProviderFactory, connectionName, options, logger)
        {
            this.completionIndex = new Lazy<AzureStorageCompletionIndex>(() => CreateCompletionIndex(this.serviceClient, settings));
        }

        public AzureStorageDurabilityProvider(
            AzureStorageOrchestrationService service,
            IStorageServiceClientProviderFactory clientProviderFactory,
            string connectionName,
            AzureStorageOptions options,
            ILogger logger)
            : base("Azure Storage", service, service, connectionName)
        {
            this.serviceClient = service;
            this.clientProviderFactory = clientProviderFactory;
            this.connectionName = connectionName;
            this.storageOptionsJson = JObject.FromObject(
                options,
                new JsonSerializer
                {
                    Converters = { new StringEnumConverter() },
                    ContractResolver = new CamelCasePropertyNamesContractResolver(),
                });
            this.logger = logger;
        }

        public override bool CheckStatusBeforeRaiseEvent => true;

        /// <summary>
        /// The app setting containing the Azure Storage connection string.
        /// </summary>
        public override string ConnectionName => this.connectionName;

        public override JObject ConfigurationJson => this.storageOptionsJson;

        public override TimeSpan MaximumDelayTime { get; set; } = TimeSpan.FromDays(6);

        public override TimeSpan LongRunningTimerIntervalLength { get; set; } = TimeSpan.FromDays(3);

        public override string EventSourceName { get; set; } = "DurableTask-AzureStorage";

        /// <inheritdoc/>
        public async override Task<IList<OrchestrationState>> GetAllOrchestrationStates(CancellationToken cancellationToken)
        {
            return await this.serviceClient.GetOrchestrationStateAsync(cancellationToken);
        }

        /// <inheritdoc/>
        public async override Task<IList<OrchestrationState>> GetOrchestrationStateWithInputsAsync(string instanceId, bool showInput = true)
        {
            return await this.serviceClient.GetOrchestrationStateAsync(instanceId, allExecutions: false, fetchInput: showInput);
        }

        /// <inheritdoc/>
        public async override Task RewindAsync(string instanceId, string reason)
        {
            await this.serviceClient.RewindTaskOrchestrationAsync(instanceId, reason);
        }

        /// <inheritdoc/>
        [Obsolete]
        public async override Task<IList<OrchestrationState>> GetAllOrchestrationStatesWithFilters(DateTime createdTimeFrom, DateTime? createdTimeTo, IEnumerable<OrchestrationRuntimeStatus> runtimeStatus, CancellationToken cancellationToken)
        {
            return await this.serviceClient.GetOrchestrationStateAsync(createdTimeFrom, createdTimeTo, runtimeStatus.Select(x => (OrchestrationStatus)x), cancellationToken);
        }

        /// <inheritdoc/>
        public async override Task<string> RetrieveSerializedEntityState(EntityId entityId, JsonSerializerSettings serializerSettings)
        {
            EntityBackendQueries entityBackendQueries = (this.serviceClient as IEntityOrchestrationService)?.EntityBackendQueries;

            if (entityBackendQueries != null) // entity queries are natively supported
            {
                var entity = await entityBackendQueries.GetEntityAsync(new DTCore.Entities.EntityId(entityId.EntityName, entityId.EntityKey), cancellation: default);

                if (entity == null)
                {
                    return null;
                }
                else
                {
                    return entity.Value.SerializedState;
                }
            }
            else // fall back to old implementation
            {
                return await this.LegacyImplementationOfRetrieveSerializedEntityState(entityId, serializerSettings);
            }
        }

        private async Task<string> LegacyImplementationOfRetrieveSerializedEntityState(EntityId entityId, JsonSerializerSettings serializerSettings)
        {
            var instanceId = EntityId.GetSchedulerIdFromEntityId(entityId);
            IList<OrchestrationState> stateList = await this.serviceClient.GetOrchestrationStateAsync(instanceId, false);

            OrchestrationState state = stateList?.FirstOrDefault();
            if (state != null
                && state.OrchestrationInstance != null
                && state.Input != null)
            {
                string serializedState;

                if (state.Input.StartsWith("http"))
                {
                    serializedState = await this.serviceClient.DownloadBlobAsync(state.Input);
                }
                else
                {
                    serializedState = state.Input;
                }

                var schedulerState = JsonConvert.DeserializeObject<SchedulerState>(serializedState, serializerSettings);

                if (schedulerState.EntityExists)
                {
                    return schedulerState.EntityState;
                }
            }

            return null;
        }

        /// <inheritdoc/>
        public async override Task<PurgeHistoryResult> PurgeInstanceHistoryByInstanceId(string instanceId)
        {
            AzureStorage.PurgeHistoryResult purgeHistoryResult =
                await this.serviceClient.PurgeInstanceHistoryAsync(instanceId);
            return new PurgeHistoryResult(purgeHistoryResult.InstancesDeleted);
        }

        /// <inheritdoc/>
        public async override Task<int> PurgeHistoryByFilters(DateTime createdTimeFrom, DateTime? createdTimeTo, IEnumerable<OrchestrationStatus> runtimeStatus)
        {
            AzureStorage.PurgeHistoryResult purgeHistoryResult =
                await this.serviceClient.PurgeInstanceHistoryAsync(createdTimeFrom, createdTimeTo, runtimeStatus);
            return purgeHistoryResult.InstancesDeleted;
        }

        /// <inheritdoc/>
        public async override Task<OrchestrationStatusQueryResult> GetOrchestrationStateWithPagination(OrchestrationStatusQueryCondition condition, CancellationToken cancellationToken)
        {
            var statusContext = await this.serviceClient.GetOrchestrationStateAsync(ConvertWebjobsDurableConditionToAzureStorageCondition(condition), condition.PageSize, condition.ContinuationToken, cancellationToken);
            return this.ConvertFrom(statusContext);
        }

        internal override Task<(IReadOnlyList<string> InstanceIds, string LastInstanceKey)> ListInstanceIdsAsync(
            ListInstanceIdsQuery query, CancellationToken cancellationToken) =>
            this.completionIndex?.Value.ListAsync(query, cancellationToken) ?? base.ListInstanceIdsAsync(query, cancellationToken);

        private static AzureStorageCompletionIndex CreateCompletionIndex(
            AzureStorageOrchestrationService service, AzureStorageOrchestrationServiceSettings settings)
        {
            // DTFx creates and deletes this container with the hub. Unlike -largemessages,
            // its contents are not subject to per-instance prefix deletes.
            var blobs = (settings.TrackingServiceClientProvider ?? settings.StorageAccountClientProvider).Blob;
            string prefix = settings.HasTrackingStoreStorageAccount ? settings.TrackingStoreNamePrefix : settings.TaskHubName;
            var index = blobs.CreateClient(blobs.CreateOptions())
                .GetBlobContainerClient(settings.TaskHubName.ToLowerInvariant() + "-applease")
                .GetBlockBlobClient("list-instance-ids/v1/" + prefix);
            var condition = new OrchestrationInstanceStatusQueryCondition
            {
                RuntimeStatus = ListInstanceIdsQuery.TerminalStatuses,
                TaskHubNames = settings.HasTrackingStoreStorageAccount ? new[] { settings.TaskHubName } : null,
                ExcludeEntities = true,
                FetchInput = false,
                FetchOutput = false,
            };
            return new AzureStorageCompletionIndex(
                index, (continuation, cancellation) => service.GetOrchestrationStateAsync(condition, 1000, continuation, cancellation));
        }

        public override bool ValidateDelayTime(TimeSpan timespan, out string errorMessage)
        {
            if (timespan > this.MaximumDelayTime)
            {
                errorMessage = $"The Azure Storage provider supports a maximum of {this.MaximumDelayTime.TotalDays} days for time-based delays";
                return false;
            }

            return base.ValidateDelayTime(timespan, out errorMessage);
        }

        /// <inheritdoc/>
        public async override Task MakeCurrentAppPrimaryAsync()
        {
            await this.serviceClient.ForceChangeAppLeaseAsync();
        }

        private OrchestrationStatusQueryResult ConvertFrom(DurableStatusQueryResult statusContext)
        {
            var results = new List<DurableOrchestrationStatus>();
            foreach (var state in statusContext.OrchestrationState)
            {
                results.Add(DurableClient.ConvertOrchestrationStateToStatus(state));
            }

            var result = new OrchestrationStatusQueryResult
            {
                DurableOrchestrationState = results,
                ContinuationToken = statusContext.ContinuationToken,
            };

            return result;
        }

        internal static OrchestrationInstanceStatusQueryCondition ConvertWebjobsDurableConditionToAzureStorageCondition(OrchestrationStatusQueryCondition condition)
        {
            return new OrchestrationInstanceStatusQueryCondition
            {
                RuntimeStatus = condition.RuntimeStatus?.Select(
                    p => (OrchestrationStatus)Enum.Parse(typeof(OrchestrationStatus), p.ToString())),
                CreatedTimeFrom = condition.CreatedTimeFrom,
                CreatedTimeTo = condition.CreatedTimeTo,
                TaskHubNames = condition.TaskHubNames,
                InstanceIdPrefix = condition.InstanceIdPrefix,
                FetchInput = condition.ShowInput,
            };
        }

        internal DurableTaskMetricsProvider GetMetricsProvider(
            string hubName,
            StorageAccountClientProvider storageAccountClientProvider,
            ILogger logger)
        {
            return new DurableTaskMetricsProvider(hubName, logger, performanceMonitor: null, storageAccountClientProvider);
        }

        /// <inheritdoc/>
        public override bool TryGetScaleMonitor(
            string functionId,
            string functionName,
            string hubName,
            string connectionName,
            out IScaleMonitor scaleMonitor)
        {
            lock (this.initLock)
            {
                if (this.singletonDurableTaskMetricsProvider == null)
                {
                    // This is only called by the ScaleController, it doesn't run in the Functions Host process.
                    this.singletonDurableTaskMetricsProvider = this.GetMetricsProvider(
                        hubName,
                        this.clientProviderFactory.GetClientProvider(connectionName),
                        this.logger);
                }

                scaleMonitor = new DurableTaskScaleMonitor(functionId, hubName, this.logger, this.singletonDurableTaskMetricsProvider);
                return true;
            }
        }

        public override bool TryGetTargetScaler(
            string functionId,
            string functionName,
            string hubName,
            string connectionName,
            out ITargetScaler targetScaler)
        {
            lock (this.initLock)
            {
                if (this.singletonDurableTaskMetricsProvider == null)
                {
                    // This is only called by the ScaleController, it doesn't run in the Functions Host process.
                    this.singletonDurableTaskMetricsProvider = this.GetMetricsProvider(
                        hubName,
                        this.clientProviderFactory.GetClientProvider(connectionName),
                        this.logger);
                }

                targetScaler = new DurableTaskTargetScaler(functionId, this.singletonDurableTaskMetricsProvider, this, this.logger);
                return true;
            }
        }

        public override void SetUseSeparateQueueForEntityWorkItems(bool newValue)
        {
            this.serviceClient.UseSeparateQueuesForEntityWorkItems = newValue;
        }
    }
}
