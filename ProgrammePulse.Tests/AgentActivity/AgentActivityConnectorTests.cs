using System.Net;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using ProgrammePulse.Models.AgentActivity;
using ProgrammePulse.Services.AgentActivity;
using ProgrammePulse.Services.Integrations;

namespace ProgrammePulse.Tests.AgentActivity;

public sealed class AgentActivityConnectorTests
{
    [Theory]
    [InlineData("https://api.anthropic.com/v1/organizations/usage_report/claude_code?starting_at=2026-12-20", "Anthropic", true)]
    [InlineData("https://api.anthropic.com/v1/messages", "Anthropic", false)]
    [InlineData("https://api.cursor.com/teams/filtered-usage-events", "Cursor", true)]
    [InlineData("http://api.cursor.com/teams/filtered-usage-events", "Cursor", false)]
    [InlineData("https://api.openai.com/v1/organization/costs?start_time=1700000000", "OpenAI", true)]
    [InlineData("https://api.openai.com.evil.test/v1/organization/costs", "OpenAI", false)]
    [InlineData("https://api.deepseek.com/user/balance", "DeepSeek", true)]
    [InlineData("https://169.254.169.254/user/balance", "DeepSeek", false)]
    public void Outbound_endpoint_policy_pins_vendor_origins_and_paths(string url, string provider, bool allowed) =>
        Assert.Equal(allowed, OutboundEndpointPolicy.IsAllowed(new Uri(url), provider));

    [Fact]
    public async Task Anthropic_client_maps_claude_code_messages_and_cost_fixtures_without_storing_emails()
    {
        const string ccFixture = """
        {
          "data": [
            {
              "actor": { "email_address": "alice@northstar.example", "type": "user_actor" },
              "date": "2026-12-20T00:00:00Z",
              "core_metrics": { "num_sessions": 4, "commits_by_claude_code": 2, "pull_requests_by_claude_code": 1 },
              "tool_actions": {
                "edit_tool": { "accepted": 10, "rejected": 2 },
                "write_tool": { "accepted": 3, "rejected": 0 }
              },
              "model_breakdown": [
                {
                  "model": "claude-sonnet-4-5",
                  "tokens": { "input": 10000, "cache_creation": 1000, "cache_read": 4000, "output": 2500 },
                  "estimated_cost": { "amount": 186, "currency": "USD" }
                }
              ]
            }
          ],
          "has_more": false
        }
        """;

        const string msgFixture = """
        {
          "data": [
            {
              "starting_at": "2026-12-20T00:00:00Z",
              "ending_at": "2026-12-21T00:00:00Z",
              "results": [
                {
                  "model": "claude-opus-4-5",
                  "uncached_input_tokens": 2000,
                  "cache_read_input_tokens": 500,
                  "cache_creation": { "ephemeral_5m_input_tokens": 100, "ephemeral_1h_input_tokens": 0 },
                  "output_tokens": 800
                }
              ]
            }
          ]
        }
        """;

        const string costFixture = """
        {
          "data": [
            {
              "starting_at": "2026-12-20T00:00:00Z",
              "ending_at": "2026-12-21T00:00:00Z",
              "results": [
                { "model": "claude-opus-4-5", "amount": "245.50", "currency": "USD" }
              ]
            }
          ]
        }
        """;

        string? seenApiKeyHeader = null;
        string? seenVersionHeader = null;
        using var http = new HttpClient(new StubHandler(req =>
        {
            seenApiKeyHeader = req.Headers.GetValues("x-api-key").Single();
            seenVersionHeader = req.Headers.GetValues("anthropic-version").Single();
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/claude_code")) return JsonOk(ccFixture);
            if (path.EndsWith("/messages")) return JsonOk(msgFixture);
            if (path.EndsWith("/cost_report")) return JsonOk(costFixture);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var client = new AnthropicAgentActivityClient(http);
        var (ok, _) = await client.VerifyAsync("fixture-anthropic-admin-key");
        Assert.True(ok);
        Assert.Equal("fixture-anthropic-admin-key", seenApiKeyHeader);
        Assert.Equal("2023-06-01", seenVersionHeader);

        var day = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var fetched = await client.FetchAsync("fixture-anthropic-admin-key", day, day);
        Assert.Equal(2, fetched.Document.Runs.Count);
        Assert.All(fetched.Document.Runs, r => Assert.Null(r.WorkItemExternalId));
        Assert.All(fetched.Document.Runs, r => Assert.DoesNotContain("alice@northstar.example", r.ExternalId));
        Assert.Equal(2, fetched.Document.Interactions.Count);
        Assert.Equal(2, fetched.Document.Costs.Count);

        var ccCost = Assert.Single(fetched.Document.Costs, c => c.RunExternalId!.StartsWith("anthropic:claude-code:"));
        Assert.Equal(15000, ccCost.InputTokens);
        Assert.Equal(2500, ccCost.OutputTokens);
        Assert.Equal(1.86m, ccCost.Amount);
        Assert.Equal("USD", ccCost.Currency);

        var msgCost = Assert.Single(fetched.Document.Costs, c => c.RunExternalId!.StartsWith("anthropic:messages:"));
        Assert.Equal(2600, msgCost.InputTokens);
        Assert.Equal(800, msgCost.OutputTokens);
        Assert.Equal(2.455m, msgCost.Amount);
    }

    [Fact]
    public async Task Cursor_client_groups_usage_events_by_run_and_maps_explicit_project_and_pr_links()
    {
        const string cursorFixture = """
        {
          "totalUsageEventsCount": 3,
          "pagination": { "numPages": 1, "currentPage": 1, "pageSize": 200, "hasNextPage": false },
          "usageEvents": [
            {
              "timestamp": "1766220000000",
              "userEmail": "dev@northstar.example",
              "conversationId": "conv-123",
              "model": "claude-4.5-sonnet",
              "kind": "Usage-based",
              "tokenUsage": { "inputTokens": 200, "outputTokens": 400, "cacheWriteTokens": 1000, "cacheReadTokens": 3000 },
              "chargedCents": 21.36,
              "product": "cursor"
            },
            {
              "timestamp": "1766220060000",
              "userEmail": "dev@northstar.example",
              "conversationId": "conv-123",
              "model": "claude-4.5-sonnet",
              "kind": "Usage-based",
              "tokenUsage": { "inputTokens": 100, "outputTokens": 200, "cacheWriteTokens": 0, "cacheReadTokens": 1000 },
              "chargedCents": 10.64,
              "product": "cursor"
            },
            {
              "timestamp": "1766223600000",
              "userEmail": "dev@northstar.example",
              "cloudAgentId": "bc-agent-01",
              "projectId": "proj-9",
              "projectName": "Payments migration",
              "repo": "northstar/payments",
              "prNumber": 412,
              "model": "composer-2.5",
              "kind": "Usage-based",
              "tokenUsage": { "inputTokens": 500, "outputTokens": 300, "cacheWriteTokens": 0, "cacheReadTokens": 0 },
              "chargedCents": 12.00,
              "product": "cursor"
            }
          ]
        }
        """;

        string? authScheme = null;
        string? authParam = null;
        using var http = new HttpClient(new StubHandler(req =>
        {
            authScheme = req.Headers.Authorization?.Scheme;
            authParam = req.Headers.Authorization?.Parameter;
            return JsonOk(cursorFixture);
        }));

        var client = new CursorAgentActivityClient(http);
        var fetched = await client.FetchAsync("fixture-cursor-key", new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 20, 23, 59, 0, DateTimeKind.Utc));

        Assert.Equal("Basic", authScheme);
        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture-cursor-key:")), authParam);
        Assert.Equal(2, fetched.Document.Runs.Count);
        Assert.Equal(3, fetched.Document.Interactions.Count);
        Assert.Single(fetched.Document.WorkItems);
        Assert.Single(fetched.Document.Artifacts);

        var convRun = Assert.Single(fetched.Document.Runs, r => r.ExternalId == "cursor:conv:conv-123");
        Assert.Null(convRun.WorkItemExternalId);
        var convCost = Assert.Single(fetched.Document.Costs, c => c.RunExternalId == convRun.ExternalId);
        Assert.Equal(5300, convCost.InputTokens);
        Assert.Equal(600, convCost.OutputTokens);
        Assert.Equal(0.32m, convCost.Amount);

        var cloudRun = Assert.Single(fetched.Document.Runs, r => r.ExternalId == "cursor:cloud:bc-agent-01");
        Assert.Equal("cursor:project:proj-9", cloudRun.WorkItemExternalId);
        var prArt = Assert.Single(fetched.Document.Artifacts);
        Assert.Equal("northstar/payments#412", prArt.Reference);
    }

    [Fact]
    public async Task OpenAi_client_combines_completions_usage_and_costs_and_keeps_missing_tokens_unknown()
    {
        const string usageFixture = """
        {
          "object": "page",
          "data": [
            {
              "object": "bucket",
              "start_time": 1766188800,
              "end_time": 1766275200,
              "results": [
                {
                  "object": "organization.usage.completions.result",
                  "input_tokens": 12000,
                  "output_tokens": 3500,
                  "num_model_requests": 14,
                  "project_id": "proj_abc",
                  "model": "gpt-5.2"
                }
              ]
            }
          ]
        }
        """;

        const string costsFixture = """
        {
          "object": "page",
          "data": [
            {
              "object": "bucket",
              "start_time": 1766188800,
              "end_time": 1766275200,
              "results": [
                {
                  "object": "organization.costs.result",
                  "amount": { "value": 0.42, "currency": "usd" },
                  "line_item": "gpt-5.2, input_tokens",
                  "model": "gpt-5.2",
                  "project_id": "proj_abc"
                },
                {
                  "object": "organization.costs.result",
                  "amount": { "value": 0.18, "currency": "usd" },
                  "line_item": "codex-mini, output_tokens",
                  "model": "codex-mini",
                  "project_id": "proj_abc"
                }
              ]
            }
          ]
        }
        """;

        using var http = new HttpClient(new StubHandler(req =>
        {
            Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
            Assert.Equal("fixture-openai-admin-key", req.Headers.Authorization?.Parameter);
            if (req.RequestUri!.AbsolutePath.EndsWith("/completions")) return JsonOk(usageFixture);
            if (req.RequestUri!.AbsolutePath.EndsWith("/costs")) return JsonOk(costsFixture);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var client = new OpenAiAgentActivityClient(http);
        var fetched = await client.FetchAsync("fixture-openai-admin-key", new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 20, 23, 0, 0, DateTimeKind.Utc));

        Assert.Equal(2, fetched.Document.Runs.Count);
        var matchedCost = Assert.Single(fetched.Document.Costs, c => c.RunExternalId!.Contains("gpt-5.2"));
        Assert.Equal(12000, matchedCost.InputTokens);
        Assert.Equal(3500, matchedCost.OutputTokens);
        Assert.Equal(0.42m, matchedCost.Amount);
        Assert.Equal("USD", matchedCost.Currency);

        // Unmatched cost bucket keeps tokens null (missing means unknown, never zero).
        var unmatchedCost = Assert.Single(fetched.Document.Costs, c => c.RunExternalId!.Contains("codex-mini"));
        Assert.Null(unmatchedCost.InputTokens);
        Assert.Null(unmatchedCost.OutputTokens);
        Assert.Equal(0.18m, unmatchedCost.Amount);
    }

    [Fact]
    public async Task DeepSeek_client_verifies_balance_without_fabricating_runs_or_spend()
    {
        const string balanceFixture = """
        {
          "is_available": true,
          "balance_infos": [
            { "currency": "USD", "total_balance": "14.25", "granted_balance": "0.00", "topped_up_balance": "14.25" }
          ]
        }
        """;

        using var http = new HttpClient(new StubHandler(_ => JsonOk(balanceFixture)));
        var client = new DeepSeekAgentActivityClient(http);

        var (ok, _) = await client.VerifyAsync("fixture-deepseek-key");
        Assert.True(ok);

        var fetched = await client.FetchAsync("fixture-deepseek-key", DateTime.UtcNow.AddDays(-7), DateTime.UtcNow);
        Assert.Empty(fetched.Document.Runs);
        Assert.Empty(fetched.Document.Costs);
        Assert.Contains("14.25 USD", fetched.Summary);
        Assert.Contains("only current credit balance", fetched.Summary);
    }

    [Fact]
    public void Vendor_import_parser_handles_claude_code_jsonl_and_drops_prompt_content()
    {
        const string jsonl = """
        {"sessionId":"sess-01","type":"user","timestamp":"2026-12-20T10:00:00Z","message":{"role":"user","content":"SECRET PROMPT DO NOT STORE"}}
        {"sessionId":"sess-01","type":"assistant","timestamp":"2026-12-20T10:01:00Z","message":{"model":"claude-sonnet-4-5","content":"SECRET OUTPUT","usage":{"input_tokens":1200,"cache_read_input_tokens":300,"output_tokens":450}}}
        """;

        var parsed = AgentActivityVendorImportParser.ParseAuto(jsonl, "claude-session.jsonl");
        Assert.True(parsed.IsValid, string.Join("; ", parsed.Errors));
        var doc = parsed.Document!;
        var run = Assert.Single(doc.Runs);
        Assert.Equal("Claude Code", run.Tool);
        Assert.Equal(2, doc.Interactions.Count);
        var cost = Assert.Single(doc.Costs);
        Assert.Equal(1500, cost.InputTokens);
        Assert.Equal(450, cost.OutputTokens);
        Assert.Null(cost.Amount);
        var serialised = System.Text.Json.JsonSerializer.Serialize(doc);
        Assert.DoesNotContain("SECRET PROMPT", serialised);
        Assert.DoesNotContain("SECRET OUTPUT", serialised);
    }

    [Fact]
    public void Vendor_import_parser_handles_codex_jsonl_gemini_gcp_csv_and_deepseek_csv()
    {
        const string codexJsonl = """
        {"session_id":"codex-99","timestamp":"2026-12-20T11:00:00Z","type":"event_msg","payload":{"prompt":"PRIVATE CODE","info":{"total_token_usage":{"input_tokens":8000,"output_tokens":1200}}}}
        """;
        var codex = AgentActivityVendorImportParser.ParseAuto(codexJsonl, "rollout-2026-12-20.jsonl");
        Assert.True(codex.IsValid, string.Join("; ", codex.Errors));
        Assert.Equal("OpenAI Codex CLI", Assert.Single(codex.Document!.Runs).Tool);
        Assert.Equal(8000, Assert.Single(codex.Document.Costs).InputTokens);
        Assert.DoesNotContain("PRIVATE CODE", System.Text.Json.JsonSerializer.Serialize(codex.Document));

        const string geminiCsv = """
        Service description,SKU description,Usage start time,Project ID,Cost,Currency
        Vertex AI,Gemini 2.5 Pro Input Tokens,2026-12-20T00:00:00Z,northstar-ai,3.45,GBP
        Compute Engine,N2 Instance Core,2026-12-20T00:00:00Z,northstar-ai,19.00,GBP
        """;
        var gemini = AgentActivityVendorImportParser.ParseAuto(geminiCsv, "gcp-billing.csv");
        Assert.True(gemini.IsValid, string.Join("; ", gemini.Errors));
        var gRun = Assert.Single(gemini.Document!.Runs);
        Assert.Equal("Google Gemini", gRun.Tool);
        var gCost = Assert.Single(gemini.Document.Costs);
        Assert.Equal(3.45m, gCost.Amount);
        Assert.Equal("GBP", gCost.Currency);
        Assert.Null(gCost.InputTokens); // Missing means unknown

        const string deepSeekCsv = """
        Date,Model,Input Tokens,Output Tokens,Cost,Currency
        2026-12-20,deepseek-reasoner,25000,6000,0.08,USD
        """;
        var ds = AgentActivityVendorImportParser.ParseAuto(deepSeekCsv, "deepseek-usage.csv");
        Assert.True(ds.IsValid, string.Join("; ", ds.Errors));
        var dsRun = Assert.Single(ds.Document!.Runs);
        Assert.Equal("DeepSeek", dsRun.Tool);
        var dsCost = Assert.Single(ds.Document.Costs);
        Assert.Equal(25000, dsCost.InputTokens);
        Assert.Equal(6000, dsCost.OutputTokens);
        Assert.Equal(0.08m, dsCost.Amount);
    }

    [Fact]
    public void Credential_protector_encrypts_round_trips_and_rejects_tampered_ciphertext()
    {
        var dp = DataProtectionProvider.Create("ProgrammePulse.Tests.AgentActivity");
        var protector = new AgentActivityCredentialProtector(dp);
        const string secret = "fixture-anthropic-protected-value";

        var protectedText = protector.Protect(new AgentActivityCredential(secret));
        Assert.DoesNotContain(secret, protectedText);
        Assert.Equal(secret, protector.Unprotect(protectedText)?.ApiKey);
        Assert.Null(protector.Unprotect("not-valid-ciphertext"));
        Assert.Null(protector.Unprotect(null));
    }

    [Fact]
    public async Task Connector_service_verifies_encrypts_syncs_and_disconnects_without_leaking_key()
    {
        var tenantId = Guid.NewGuid();
        var repo = new InMemoryAgentActivityRepo();
        var protector = new AgentActivityCredentialProtector(DataProtectionProvider.Create("ProgrammePulse.Tests.ConnectorSvc"));
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.Zero));
        const string secretKey = "fixture-cursor-protected-value";

        using var http = new HttpClient(new StubHandler(_ => JsonOk("""
        { "usageEvents": [], "pagination": { "hasNextPage": false } }
        """)));
        var registry = new AgentActivityVendorClientRegistry([new CursorAgentActivityClient(http)]);
        var svc = new AgentActivityConnectorService(repo, protector, registry, clock);

        var connected = await svc.ConnectAsync(tenantId, AgentActivityProviders.Cursor, secretKey, 42);
        Assert.True(connected.Succeeded, connected.Message);
        Assert.DoesNotContain(secretKey, connected.Message);
        Assert.DoesNotContain(secretKey, repo.StoredSecret ?? string.Empty);

        var synced = await svc.SyncAsync(tenantId, AgentActivityProviders.Cursor, 7, 42);
        Assert.True(synced.Succeeded, synced.Message);
        Assert.Single(repo.SavedImports);

        var disconnected = await svc.DisconnectAsync(tenantId, AgentActivityProviders.Cursor);
        Assert.True(disconnected.Succeeded);
        Assert.Null(repo.StoredSecret);
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class InMemoryAgentActivityRepo : IAgentActivityRepository
    {
        public string? StoredSecret { get; private set; }
        public string Status { get; private set; } = AgentActivityConnectionStatus.Disconnected;
        public List<AgentActivityDocument> SavedImports { get; } = [];

        public Task SaveImportAsync(Guid tenantId, Guid importKey, string fileName, AgentActivityDocument document, int? memberId, DateTime importedAtUtc, CancellationToken cancellationToken = default)
        {
            SavedImports.Add(document);
            return Task.CompletedTask;
        }

        public Task<AgentActivityData> ReadAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(AgentActivityData.Empty);

        public Task<IReadOnlyList<AgentActivityConnectionSummary>> ListConnectionsAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentActivityConnectionSummary>>([]);

        public Task<(string Status, string? ProtectedCredentialJson)?> GetConnectionSecretAsync(Guid tenantId, string provider, CancellationToken cancellationToken = default) =>
            Task.FromResult<(string, string?)?>(StoredSecret is null ? null : (Status, StoredSecret));

        public Task UpsertConnectionAsync(Guid tenantId, string provider, string status, string protectedCredentialJson, int? connectedByMemberId, DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            Status = status;
            StoredSecret = protectedCredentialJson;
            return Task.CompletedTask;
        }

        public Task<bool> DisconnectConnectionAsync(Guid tenantId, string provider, DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            Status = AgentActivityConnectionStatus.Disconnected;
            StoredSecret = null;
            return Task.FromResult(true);
        }

        public Task RecordSyncOutcomeAsync(Guid tenantId, string provider, string status, string? summary, string? error, DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            Status = status;
            return Task.CompletedTask;
        }
    }
}
