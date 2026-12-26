using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Liunium.Abstractions.Ports;
using Liunium.Models;
using Liunium.Models.Harness;

namespace Liunium.Api.Tests;

public sealed class MultiModelHealthAndProbeTests
{
    private sealed class Factory(string root) : IsolatedApiFactory
    {
        protected override bool UsesManagedStorage => false;
        protected override void ConfigureIsolatedWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(root);
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Warning",
                ["TinadecPersistence:Sqlite:DatabasePath"] = Path.Combine(root, "test.db"),
                ["TinadecPersistence:DataRoot"] = Path.Combine(root, "data"),
                ["TinadecModelHealth:Enabled"] = "true",
                ["TinadecModelHealth:FailureThreshold"] = "2",
                ["TinadecModelHealth:CooldownSeconds"] = "90"
            }));
        }
    }

    [Fact]
    public void ApplyHttpResolutionOptions_AppliesCustomHeadersAndTimeout_SkipsRestricted()
    {
        using var http = new HttpClient();
        var timeout = AgentChatClientFactory.ApplyHttpResolutionOptions(http, new ChatResolution
        {
            CustomHeaders = new Dictionary<string, string>
            {
                ["X-Custom-Relay"] = "abc-123",
                ["HTTP-Referer"] = "https://liunium.dev",
                ["Host"] = "evil.example",
                ["Content-Length"] = "999",
                ["X-Bad"] = "line1\r\nline2"
            },
            TimeoutSeconds = 42
        });

        Assert.Equal(TimeSpan.FromSeconds(42), timeout);
        Assert.Equal(TimeSpan.FromSeconds(42), http.Timeout);
        Assert.Equal("abc-123", http.DefaultRequestHeaders.GetValues("X-Custom-Relay").Single());
        Assert.Equal("https://liunium.dev", http.DefaultRequestHeaders.GetValues("HTTP-Referer").Single());
        Assert.False(http.DefaultRequestHeaders.Contains("Host"));
        Assert.False(http.DefaultRequestHeaders.Contains("Content-Length"));
        Assert.False(http.DefaultRequestHeaders.Contains("X-Bad"));
    }

    [Fact]
    public async Task ProviderValidation_AndModelHealth_AndReset_AndCatalog_WorkEndToEnd()
    {
        var root = ApiTestStorage.CreateRoot("model-health-api");
        try
        {
            using var factory = new Factory(root);
            using var client = factory.CreateClient();

            // Invalid headers rejected
            var badHdr = await client.PostAsJsonAsync("/api/v1/model-providers", new
            {
                driver = "openai",
                protocol = "openai-chat",
                display_name = "BadHeaders",
                base_url = "https://api.openai.com/v1",
                model = "gpt-4o-mini",
                api_key = "sk-test",
                headers = new Dictionary<string, string> { ["X-Bad"] = "foo\nbar" }
            });
            Assert.Equal(HttpStatusCode.BadRequest, badHdr.StatusCode);

            // Invalid timeout rejected
            var badTimeout = await client.PostAsJsonAsync("/api/v1/model-providers", new
            {
                driver = "openai",
                protocol = "openai-chat",
                display_name = "BadTimeout",
                base_url = "https://api.openai.com/v1",
                model = "gpt-4o-mini",
                api_key = "sk-test",
                timeout_seconds = 1
            });
            Assert.Equal(HttpStatusCode.BadRequest, badTimeout.StatusCode);

            // Valid provider with custom headers, timeout, default_variant
            var okResp = await client.PostAsJsonAsync("/api/v1/model-providers", new
            {
                driver = "openai",
                protocol = "openai-chat",
                display_name = "PrimaryChat",
                base_url = "https://api.openai.com/v1",
                model = "gpt-4o-mini",
                api_key = "sk-test",
                timeout_seconds = 35,
                default_variant = "high",
                headers = new Dictionary<string, string>
                {
                    ["X-Title"] = "Liunium",
                    ["X-Custom-Token"] = "super-secret"
                }
            });
            okResp.EnsureSuccessStatusCode();
            var created = await okResp.Content.ReadFromJsonAsync<JsonElement>();
            var providerId = created.GetProperty("id").GetGuid();
            Assert.Equal(35, created.GetProperty("timeout_seconds").GetInt32());
            Assert.Equal("high", created.GetProperty("default_variant").GetString());
            Assert.Equal("Liunium", created.GetProperty("headers").GetProperty("X-Title").GetString());
            Assert.Equal("***", created.GetProperty("headers").GetProperty("X-Custom-Token").GetString());

            // Trip cooldown in ModelHealthRegistry
            using (var scope = factory.Services.CreateScope())
            {
                var health = scope.ServiceProvider.GetRequiredService<ModelHealthRegistry>();
                await health.RecordFailureAsync(providerId, "gpt-4o-mini", "rate_limited");
                await health.RecordFailureAsync(providerId, "gpt-4o-mini", "provider_server_error");
            }

            // GET /api/v1/model-health exposes cooling state and remaining_cooldown_seconds
            var healthResp = await client.GetFromJsonAsync<JsonElement>("/api/v1/model-health");
            Assert.True(healthResp.GetProperty("enabled").GetBoolean());
            Assert.Equal(2, healthResp.GetProperty("failure_threshold").GetInt32());
            Assert.Equal(90, healthResp.GetProperty("cooldown_seconds").GetInt32());
            var item = healthResp.GetProperty("items").EnumerateArray()
                .Single(x => x.GetProperty("provider_instance_id").GetGuid() == providerId);
            Assert.Equal("cooling", item.GetProperty("status").GetString());
            Assert.True(item.GetProperty("is_cooling").GetBoolean());
            Assert.True(item.GetProperty("remaining_cooldown_seconds").GetInt32() > 0);
            Assert.Equal("PrimaryChat", item.GetProperty("provider_display_name").GetString());
            Assert.Equal("openai-chat", item.GetProperty("protocol").GetString());
            Assert.Equal("provider_server_error", item.GetProperty("last_category").GetString());

            // GET /api/v1/model-catalog exposes providers + routes + health
            var catalog = await client.GetFromJsonAsync<JsonElement>("/api/v1/model-catalog");
            Assert.True(catalog.GetProperty("providers").EnumerateArray().Any(x => x.GetProperty("id").GetGuid() == providerId));
            Assert.True(catalog.GetProperty("health").EnumerateArray().Any(x => x.GetProperty("provider_instance_id").GetGuid() == providerId));

            // POST /api/v1/model-health/reset clears cooldown
            var resetResp = await client.PostAsJsonAsync("/api/v1/model-health/reset", new { provider_instance_id = providerId, model = "gpt-4o-mini" });
            resetResp.EnsureSuccessStatusCode();
            var resetJson = await resetResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(resetJson.GetProperty("reset").GetBoolean());
            Assert.Equal(1, resetJson.GetProperty("cleared").GetInt32());

            var afterReset = await client.GetFromJsonAsync<JsonElement>("/api/v1/model-health");
            var resetItem = afterReset.GetProperty("items").EnumerateArray()
                .Single(x => x.GetProperty("provider_instance_id").GetGuid() == providerId);
            Assert.False(resetItem.GetProperty("is_cooling").GetBoolean());
            Assert.Equal("healthy", resetItem.GetProperty("status").GetString());
            Assert.Equal(0, resetItem.GetProperty("remaining_cooldown_seconds").GetInt32());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
