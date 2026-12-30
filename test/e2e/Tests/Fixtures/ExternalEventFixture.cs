// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using Xunit.Abstractions;

namespace Microsoft.Azure.Durable.Tests.DotnetIsolatedE2E;

public class ExternalEventFixture : FunctionAppFixture
{
    public ExternalEventFixture(IMessageSink messageSink)
        : base(messageSink)
    {
        this.functionAppProcess.AdditionalEnvironmentVariables = new Dictionary<string, string>
        {
            ["AzureFunctionsJobHost__extensions__durableTask__validateReservedInstanceIds"] = "true",
        };
    }

    internal static bool HasConfiguredHost => Constants.Configuration["FunctionAppUrl"] is not null;

    // xUnit initializes collection fixtures even when every selected test is skipped.
    public override Task InitializeAsync() => HasConfiguredHost ? Task.CompletedTask : base.InitializeAsync();
}
