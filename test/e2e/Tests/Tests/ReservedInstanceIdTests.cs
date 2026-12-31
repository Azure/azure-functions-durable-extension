// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.Azure.Durable.Tests.DotnetIsolatedE2E;

[Collection(Constants.FunctionAppCollectionName)]
public class ReservedInstanceIdTests
{
    private readonly FunctionAppFixture fixture;

    public ReservedInstanceIdTests(FunctionAppFixture fixture, ITestOutputHelper testOutputHelper)
    {
        this.fixture = fixture;
        this.fixture.TestLogs.UseTestLogger(testOutputHelper);
    }

    [Theory]
    [InlineData("orchestrators/HelloCities/@counter@reserved", "must not start with @")]
    [InlineData("orchestrators/HelloCities/%40counter%40reserved", "must not start with @")]
    [InlineData("orchestrators/@counter/valid-instance-id", "must not start with @")]
    [InlineData("orchestrators/%40counter/valid-instance-id", "must not start with @")]
    [InlineData("instances/@counter@reserved/raiseEvent/op", "must not start with @")]
    [InlineData("instances/%40counter%40reserved/raiseEvent/release", "must not start with @")]
    [InlineData("instances/@counter@reserved/restart", "must not start with @")]
    [InlineData("instances/%40counter%40reserved/restart", "must not start with @")]
    public async Task HttpManagementEndpoints_RejectReservedPrefix(string relativePath, string expectedError)
    {
        using HttpResponseMessage response = await SendDurableWebhookPostAsync(relativePath, JsonContent.Create(new { }));
        string body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(expectedError, body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HttpStartNew_RejectsOverlongInstanceId_AndAcceptsNonLeadingAt()
    {
        string overlongId = new string('a', 257);
        using HttpResponseMessage rejected = await SendDurableWebhookPostAsync($"orchestrators/HelloCities/{overlongId}");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("256", await rejected.Content.ReadAsStringAsync());

        string validId = $"order@42-{Guid.NewGuid():N}";
        using HttpResponseMessage accepted = await SendDurableWebhookPostAsync($"orchestrators/HelloCities/{Uri.EscapeDataString(validId)}");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        string statusQueryGetUri = await DurableHelpers.ParseStatusQueryGetUriAsync(accepted);
        await DurableHelpers.WaitForOrchestrationStateAsync(statusQueryGetUri, "Completed", 30);
    }

    [Fact]
    public async Task ClientRaiseEvent_RejectsReservedInstanceId()
    {
        string jsonContent = JsonSerializer.Serialize($"@counter@{Guid.NewGuid():N}");
        using HttpResponseMessage response = await HttpHelpers.InvokeHttpTriggerWithBody(
            "SendExternalEvent_HttpStart",
            jsonContent,
            "application/json");
        string responseContent = await response.Content.ReadAsStringAsync();

        LanguageType language = this.fixture.functionLanguageLocalizer.GetLanguageType();
        if (language == LanguageType.PowerShell)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("400 (Bad Request)", responseContent, StringComparison.OrdinalIgnoreCase);
            return;
        }

        if (language == LanguageType.Python)
        {
            // Python's durable SDK maps any HTTP 400 from raiseEvent to a fixed exception message
            // (whereas 404 maps to "No instance with ID ... found" and 202 succeeds).
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.True(
                responseContent.Contains("must not start with @", StringComparison.OrdinalIgnoreCase)
                || responseContent.Contains("Only application/json request content is supported", StringComparison.OrdinalIgnoreCase),
                $"Expected HTTP 400 rejection from Python raise_event, but got status {response.StatusCode} and body: '{responseContent}'.");
            return;
        }

        Assert.False(response.IsSuccessStatusCode);
        string combined = responseContent + "\n" + string.Join("\n", this.fixture.TestLogs.CoreToolsLogs);
        Assert.True(
            combined.Contains("must not start with @", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("starting with '@' are reserved", StringComparison.OrdinalIgnoreCase),
            $"Expected reserved '@' rejection in response or host logs, but got status {response.StatusCode} and body: '{responseContent}'.");
    }

    [Fact]
    [Trait("PowerShell", "Skip")] // RestartAsync not yet implemented in PowerShell
    [Trait("Java", "Skip")] // RestartAsync not yet implemented in Java
    [Trait("Python", "Skip")] // RestartAsync not supported in Python
    [Trait("Node", "Skip")] // RestartAsync not supported in Node
    public async Task ClientRestart_RejectsReservedInstanceId()
    {
        string payload = JsonSerializer.Serialize(new
        {
            InstanceId = $"@counter@{Guid.NewGuid():N}",
            RestartWithNewInstanceId = false,
        });
        using HttpResponseMessage response = await HttpHelpers.InvokeHttpTriggerWithBody(
            "RestartOrchestration_HttpRestartWithErrorHandling",
            payload,
            "application/json");
        string responseContent = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(
            responseContent.Contains("must not start with @", StringComparison.OrdinalIgnoreCase)
            || responseContent.Contains("starting with '@' are reserved", StringComparison.OrdinalIgnoreCase),
            $"Expected reserved '@' rejection in response body, but got: '{responseContent}'.");
    }

    private static async Task<HttpResponseMessage> SendDurableWebhookPostAsync(string relativePath, HttpContent? content = null)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{Constants.FunctionsHostUrl}/runtime/webhooks/durabletask/{relativePath}")
        {
            Content = content,
        };

        string? systemKey = Environment.GetEnvironmentVariable("E2E_TEST_DURABLE_SYSTEM_KEY");
        if (!string.IsNullOrWhiteSpace(systemKey))
        {
            request.Headers.Add("x-functions-key", systemKey);
        }

        return await client.SendAsync(request);
    }
}
