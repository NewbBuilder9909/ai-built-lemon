using System.Net;
using System.Text;
using System.Text.Json;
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
    [InlineData("https://openrouter.ai/api/v1/activity", "OpenRouter", true)]
    [InlineData("https://management-api.x.ai/v1/billing/teams/team-1/usage", "xAI", true)]
    [InlineData("https://api.github.com/orgs/northstar/copilot/metrics/reports/organization-28-day/latest", "GitHubCopilot", true)]
    [InlineData("https://server.codeium.com/api/v1/CascadeAnalytics", "Windsurf", true)]
    public void Outbound_endpoint_policy_pins_vendor_origins_and_paths(string url, string provider, bool allowed) =>
        Assert.Equal(allowed, OutboundEndpointPolicy.IsAllowed(new Uri(url), provider));

    [Fact]
    public async Task Anthropic_client_maps_models_tokens_and_costs_without_storing_emails()
    {
        const string ccFixture = """
        {
          "data": [
            {
              "actor": { "email_address": "alice@northstar.example", "type": "user_actor" },
              "date": "2026-12-20T00:00:00Z",
              "tool_actions": { "edit_tool": { "accepted": 10, "rejected": 2 } },
              "model_breakdown": [
                {
                  "model": "claude-sonnet-4-5",
                  "tokens": { "input": 10000, "cache_creation": 1000, "cache_read": 4000, "output": 2500 },
                  "estimated_cost": { "amount": 186, "currency": "USD" }
                }
              ]
            }
          ]
        }
        """;
        const string msgFixture = """
        {
          "data": [
            {
              "starting_at": "2026-12-20T00:00:00Z",
              "ending_at": "2026-12-21T00:00:00Z",
              "results": [
                { "model": "claude-opus-4-5", "uncached_input_tokens": 2000, "cache_read_input_tokens": 500, "cache_creation": { "ephemeral_5m_input_tokens": 100, "ephemeral_1h_input_tokens": 0 }, "output_tokens": 800 }
              ]
            }
          ]
        }
        """;
        const string costFixture = """
        { "data": [ { "starting_at": "2026-12-20T00:00:00Z", "ending_at": "2026-12-21T00:00:00Z", "results": [ { "model": "claude-opus-4-5", "amount": "245.50", "currency": "USD" } ] } ] }
        """;

        using var http = new HttpClient(new StubHandler(req =>
        {
            Assert.Equal("fixture-anthropic-admin-key", req.Headers.GetValues("x-api-key").Single());
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/claude_code")) return JsonOk(ccFixture);
            if (path.EndsWith("/messages")) return JsonOk(msgFixture);
            if (path.EndsWith("/cost_report")) return JsonOk(costFixture);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var client = new AnthropicAgentActivityClient(http);
        Assert.True((await client.VerifyAsync("fixture-anthropic-admin-key", null)).Ok);
        var day = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var fetched = await client.FetchAsync("fixture-anthropic-admin-key", null, day, day);

        Assert.Equal(2, fetched.Document.Runs.Count);
        Assert.Contains(fetched.Document.Runs, r => r.Model == "claude-sonnet-4-5");
        Assert.Contains(fetched.Document.Runs, r => r.Model == "claude-opus-4-5");
        Assert.All(fetched.Document.Runs, r => Assert.DoesNotContain("alice@northstar.example", r.ExternalId));
    }

    [Fact]
    public async Task Cursor_client_maps_runs_models_explicit_projects_and_pr_artefacts()
    {
        const string cursorFixture = """
        {
          "pagination": { "hasNextPage": false },
          "usageEvents": [
            {
              "timestamp": "1766220000000", "userEmail": "dev@northstar.example", "conversationId": "conv-123",
              "model": "claude-4.5-sonnet", "kind": "Usage-based",
              "tokenUsage": { "inputTokens": 200, "outputTokens": 400, "cacheWriteTokens": 1000, "cacheReadTokens": 3000 },
              "chargedCents": 21.36
            },
            {
              "timestamp": "1766223600000", "userEmail": "dev@northstar.example", "cloudAgentId": "bc-agent-01",
              "projectId": "proj-9", "projectName": "Payments migration", "repo": "northstar/payments", "prNumber": 412,
              "model": "composer-2.5", "kind": "Usage-based",
              "tokenUsage": { "inputTokens": 500, "outputTokens": 300, "cacheWriteTokens": 0, "cacheReadTokens": 0 },
              "chargedCents": 12.00
            }
          ]
        }
        """;

        using var http = new HttpClient(new StubHandler(req =>
        {
            Assert.Equal("Basic", req.Headers.Authorization?.Scheme);
            return JsonOk(cursorFixture);
        }));

        var client = new CursorAgentActivityClient(http);
        var fetched = await client.FetchAsync("fixture-cursor-key", null, new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 20, 23, 59, 0, DateTimeKind.Utc));
        Assert.Equal("claude-4.5-sonnet", Assert.Single(fetched.Document.Runs, r => r.ExternalId == "cursor:conv:conv-123").Model);
        Assert.Equal("composer-2.5", Assert.Single(fetched.Document.Runs, r => r.ExternalId == "cursor:cloud:bc-agent-01").Model);
        Assert.Equal("northstar/payments#412", Assert.Single(fetched.Document.Artifacts).Reference);
    }

    [Fact]
    public async Task OpenAi_OpenRouter_Xai_GitHubCopilot_Windsurf_and_DeepSeek_clients_map_fixtures()
    {
        // OpenAI
        using (var http = new HttpClient(new StubHandler(req =>
            req.RequestUri!.AbsolutePath.EndsWith("/completions")
                ? JsonOk("""{ "data": [ { "start_time": 1766188800, "end_time": 1766275200, "results": [ { "input_tokens": 12000, "output_tokens": 3500, "num_model_requests": 14, "project_id": "proj_abc", "model": "gpt-5.2" } ] } ] }""")
                : JsonOk("""{ "data": [ { "start_time": 1766188800, "end_time": 1766275200, "results": [ { "amount": { "value": 0.42, "currency": "usd" }, "line_item": "gpt-5.2, input_tokens", "model": "gpt-5.2", "project_id": "proj_abc" } ] } ] }"""))))
        {
            var res = await new OpenAiAgentActivityClient(http).FetchAsync("fixture-openai-admin-key", null, new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 20, 23, 0, 0, DateTimeKind.Utc));
            Assert.Equal("gpt-5.2", Assert.Single(res.Document.Runs).Model);
            Assert.Equal(0.42m, Assert.Single(res.Document.Costs).Amount);
        }

        // OpenRouter (including Amazon Ergo routed via OpenRouter)
        using (var http = new HttpClient(new StubHandler(_ => JsonOk("""
        { "data": [ { "date": "2026-12-20", "endpoint_id": "ep-1", "model": "amazon/ergo", "provider_name": "Amazon Bedrock", "prompt_tokens": 5000, "cached_tokens": 500, "completion_tokens": 1200, "requests": 9, "usage": 0.035 } ] }
        """))))
        {
            var res = await new OpenRouterAgentActivityClient(http).FetchAsync("fixture-or-key", null, new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc));
            var run = Assert.Single(res.Document.Runs);
            Assert.Equal("OpenRouter", run.Tool);
            Assert.Equal("amazon/ergo", run.Model);
            var cost = Assert.Single(res.Document.Costs);
            Assert.Equal(5500, cost.InputTokens);
            Assert.Equal(0.035m, cost.Amount);
        }

        // xAI Management Billing API
        using (var http = new HttpClient(new StubHandler(_ => JsonOk("""
        { "timeSeries": [ { "groupLabels": ["Chat grok-4-0709"], "dataPoints": [ { "timestamp": "2026-12-20T00:00:00Z", "values": [1.25] } ] } ] }
        """))))
        {
            var res = await new XaiAgentActivityClient(http).FetchAsync("fixture-xai-key", "team-northstar", new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 20, 23, 0, 0, DateTimeKind.Utc));
            var run = Assert.Single(res.Document.Runs);
            Assert.Equal("xAI / Grok", run.Tool);
            Assert.Equal("grok-4-0709", run.Model);
            Assert.Equal(1.25m, Assert.Single(res.Document.Costs).Amount);
        }

        // GitHub Copilot Org Metrics
        using (var http = new HttpClient(new StubHandler(_ => JsonOk("""
        { "report_start_day": "2026-11-23", "report_end_day": "2026-12-20", "download_links": ["https://example.invalid/report.json"], "day_totals": [ { "day": "2026-12-20", "totals_by_model_feature": [ { "model": "claude-sonnet-4.5", "feature": "agent_edit", "code_generation_activity_count": 42 } ] } ] }
        """))))
        {
            var res = await new GitHubCopilotAgentActivityClient(http).FetchAsync("fixture-gh-token", "northstar-digital", new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 20, 23, 0, 0, DateTimeKind.Utc));
            var run = Assert.Single(res.Document.Runs);
            Assert.Equal("GitHub Copilot", run.Tool);
            Assert.Equal("claude-sonnet-4.5", run.Model);
            Assert.Empty(res.Document.Costs); // Missing cost stays unknown
        }

        // Windsurf Cascade Analytics
        using (var http = new HttpClient(new StubHandler(_ => JsonOk("""
        { "queryResults": [ { "cascadeRuns": { "cascadeRuns": [ { "day": "2026-12-20", "model": "swe-1.5", "messagesSent": 31 } ] } } ] }
        """))))
        {
            var res = await new WindsurfAgentActivityClient(http).FetchAsync("fixture-windsurf-key", null, new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 20, 23, 0, 0, DateTimeKind.Utc));
            Assert.Equal("swe-1.5", Assert.Single(res.Document.Runs).Model);
        }

        // DeepSeek Balance API (never fabricates runs/costs)
        using (var http = new HttpClient(new StubHandler(_ => JsonOk("""
        { "is_available": true, "balance_infos": [ { "currency": "USD", "total_balance": "14.25" } ] }
        """))))
        {
            var res = await new DeepSeekAgentActivityClient(http).FetchAsync("fixture-deepseek-key", null, DateTime.UtcNow.AddDays(-7), DateTime.UtcNow);
            Assert.Empty(res.Document.Runs);
            Assert.Empty(res.Document.Costs);
            Assert.Contains("14.25 USD", res.Summary);
        }
    }

    [Fact]
    public void Importers_handle_amazon_bedrock_ergo_opencode_cline_aider_claude_codex_gemini_and_deepseek_and_drop_prompts()
    {
        // 1. Amazon Bedrock CUR CSV (with Amazon Ergo)
        const string bedrockCur = """
        line_item_product_code,line_item_usage_start_date,line_item_usage_type,line_item_line_item_description,line_item_unblended_cost,line_item_currency_code
        AmazonBedrock,2026-12-20T00:00:00Z,USE1-AmazonErgo-InputTokens,Amazon Ergo on-demand input tokens,2.15,USD
        AmazonS3,2026-12-20T00:00:00Z,USE1-TimedStorage,Standard storage,0.50,USD
        """;
        var curRes = AgentActivityVendorImportParser.ParseAuto(bedrockCur, "aws-cur-dec2026.csv");
        Assert.True(curRes.IsValid, string.Join("; ", curRes.Errors));
        var curRun = Assert.Single(curRes.Document!.Runs);
        Assert.Equal("Amazon Bedrock", curRun.Tool);
        Assert.Equal("Amazon Ergo", curRun.Model);
        Assert.Equal(2.15m, Assert.Single(curRes.Document.Costs).Amount);
        Assert.Null(Assert.Single(curRes.Document.Costs).InputTokens);

        // 2. Amazon Bedrock Model Invocation Log JSONL (with amazon.ergo-v1, drops prompt/output bodies)
        const string bedrockLog = """
        {"timestamp":"2026-12-20T14:00:00Z","modelId":"amazon.ergo-v1","operation":"Converse","requestId":"req-ergo-1","input":{"inputTokenCount":6400,"inputBodyJson":{"prompt":"SECRET BEDROCK PROMPT"}},"output":{"outputTokenCount":1800,"outputBodyJson":{"completion":"SECRET BEDROCK OUTPUT"}}}
        """;
        var bLogRes = AgentActivityVendorImportParser.ParseAuto(bedrockLog, "bedrock-invocations.jsonl");
        Assert.True(bLogRes.IsValid, string.Join("; ", bLogRes.Errors));
        var bRun = Assert.Single(bLogRes.Document!.Runs);
        Assert.Equal("Amazon Bedrock", bRun.Tool);
        Assert.Equal("amazon.ergo-v1", bRun.Model);
        Assert.Equal(6400, Assert.Single(bLogRes.Document.Costs).InputTokens);
        Assert.DoesNotContain("SECRET BEDROCK", JsonSerializer.Serialize(bLogRes.Document));

        // 3. OpenCode session JSON export (running Amazon Ergo, drops message parts)
        const string openCodeJson = """
        {"info":{"id":"oc-sess-1","title":"SECRET TITLE"},"messages":[{"info":{"role":"assistant","modelID":"amazon.ergo-v1","time":{"created":1766230000000},"tokens":{"input":3200,"output":900},"cost":0.04},"parts":[{"type":"text","text":"SECRET OPENCODE TEXT"}]}]}
        """;
        var ocRes = AgentActivityVendorImportParser.ParseAuto(openCodeJson, "opencode-session.json");
        Assert.True(ocRes.IsValid, string.Join("; ", ocRes.Errors));
        Assert.Equal("OpenCode", Assert.Single(ocRes.Document!.Runs).Tool);
        Assert.Equal("amazon.ergo-v1", Assert.Single(ocRes.Document.Runs).Model);
        Assert.DoesNotContain("SECRET OPENCODE", JsonSerializer.Serialize(ocRes.Document));
        Assert.DoesNotContain("SECRET TITLE", JsonSerializer.Serialize(ocRes.Document));

        // 4. Cline taskHistory.json (drops task prompt text)
        const string clineJson = """
        [{"id":"task-1","ts":1766231000000,"task":"SECRET CLINE PROMPT","modelId":"claude-sonnet-4-5","tokensIn":4000,"tokensOut":1100,"totalCost":0.12}]
        """;
        var clineRes = AgentActivityVendorImportParser.ParseAuto(clineJson, "taskHistory.json");
        Assert.True(clineRes.IsValid, string.Join("; ", clineRes.Errors));
        Assert.Equal("Cline", Assert.Single(clineRes.Document!.Runs).Tool);
        Assert.Equal("claude-sonnet-4-5", Assert.Single(clineRes.Document.Runs).Model);
        Assert.DoesNotContain("SECRET CLINE PROMPT", JsonSerializer.Serialize(clineRes.Document));

        // 5. Aider --analytics-log JSONL
        const string aiderJsonl = """
        {"event":"message_send","time":"2026-12-20T15:00:00Z","properties":{"main_model":"deepseek/deepseek-reasoner","prompt_tokens":3000,"completion_tokens":750,"cost":0.02,"text":"SECRET AIDER TEXT"}}
        """;
        var aiderRes = AgentActivityVendorImportParser.ParseAuto(aiderJsonl, "aider-analytics.jsonl");
        Assert.True(aiderRes.IsValid, string.Join("; ", aiderRes.Errors));
        Assert.Equal("Aider", Assert.Single(aiderRes.Document!.Runs).Tool);
        Assert.Equal("deepseek/deepseek-reasoner", Assert.Single(aiderRes.Document.Runs).Model);
        Assert.DoesNotContain("SECRET AIDER TEXT", JsonSerializer.Serialize(aiderRes.Document));

        // 6. Claude Code JSONL (running amazon.ergo via Bedrock) + Codex JSONL + Gemini CSV + DeepSeek CSV
        const string claudeJsonl = """
        {"sessionId":"sess-01","type":"assistant","timestamp":"2026-12-20T10:01:00Z","message":{"model":"amazon.ergo-v1","content":"SECRET OUTPUT","usage":{"input_tokens":1200,"cache_read_input_tokens":300,"output_tokens":450}}}
        """;
        var cc = AgentActivityVendorImportParser.ParseAuto(claudeJsonl, "claude-session.jsonl");
        Assert.True(cc.IsValid);
        Assert.Equal("amazon.ergo-v1", Assert.Single(cc.Document!.Runs).Model);
        Assert.DoesNotContain("SECRET OUTPUT", JsonSerializer.Serialize(cc.Document));

        const string geminiCsv = """
        Service description,SKU description,Usage start time,Project ID,Cost,Currency
        Vertex AI,Gemini 2.5 Pro Input Tokens,2026-12-20T00:00:00Z,northstar-ai,3.45,GBP
        """;
        var gem = AgentActivityVendorImportParser.ParseAuto(geminiCsv, "gcp-billing.csv");
        Assert.True(gem.IsValid);
        Assert.Equal("Gemini 2.5 Pro Input Tokens", Assert.Single(gem.Document!.Runs).Model);

        const string deepSeekCsv = """
        Date,Model,Input Tokens,Output Tokens,Cost,Currency
        2026-12-20,deepseek-reasoner,25000,6000,0.08,USD
        """;
        var ds = AgentActivityVendorImportParser.ParseAuto(deepSeekCsv, "deepseek-usage.csv");
        Assert.True(ds.IsValid);
        Assert.Equal("deepseek-reasoner", Assert.Single(ds.Document!.Runs).Model);
    }

    [Fact]
    public void Report_groups_explicit_models_and_keeps_missing_model_unknown()
    {
        var data = new AgentActivityData(
            [],
            [
                new AgentRun("r1", "Claude Code", null, null, "agent", "completed", null, null, null, "amazon.ergo-v1"),
                new AgentRun("r2", "OpenCode", null, null, "agent", "completed", null, null, null, "amazon.ergo-v1"),
                new AgentRun("r3", "Cursor", null, null, "agent", "completed", null, null, null, null),
            ],
            [], [], [], [],
            [new AgentActivityImportSummary(Guid.NewGuid(), "test.json", null, null, false, false, 3, DateTime.UtcNow)]);

        var report = AgentActivityReportBuilder.Build(data);
        Assert.Equal(2, report.Models.Count);
        var ergo = Assert.Single(report.Models, m => m.Model == "amazon.ergo-v1");
        Assert.Equal(2, ergo.Runs);
        Assert.Contains("Claude Code", ergo.Tools);
        Assert.Contains("OpenCode", ergo.Tools);
        var unknown = Assert.Single(report.Models, m => !m.IsReported);
        Assert.Equal("Unknown (not reported)", unknown.Model);
        Assert.Equal(1, unknown.Runs);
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
    }

    [Fact]
    public async Task Connector_service_verifies_encrypts_syncs_and_disconnects_without_leaking_key()
    {
        var tenantId = Guid.NewGuid();
        var repo = new InMemoryAgentActivityRepo();
        var protector = new AgentActivityCredentialProtector(DataProtectionProvider.Create("ProgrammePulse.Tests.ConnectorSvc"));
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.Zero));
        const string secretKey = "fixture-cursor-protected-value";

        using var http = new HttpClient(new StubHandler(_ => JsonOk("""{ "usageEvents": [], "pagination": { "hasNextPage": false } }""")));
        var registry = new AgentActivityVendorClientRegistry([new CursorAgentActivityClient(http)]);
        var svc = new AgentActivityConnectorService(repo, protector, registry, clock);

        var connected = await svc.ConnectAsync(tenantId, AgentActivityProviders.Cursor, secretKey, null, 42);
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
        public string? StoredScope { get; private set; }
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

        public Task<(string Status, string? Scope, string? ProtectedCredentialJson)?> GetConnectionSecretAsync(Guid tenantId, string provider, CancellationToken cancellationToken = default) =>
            Task.FromResult<(string, string?, string?)?>(StoredSecret is null ? null : (Status, StoredScope, StoredSecret));

        public Task UpsertConnectionAsync(Guid tenantId, string provider, string status, string? scope, string protectedCredentialJson, int? connectedByMemberId, DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            Status = status;
            StoredScope = scope;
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
