using System.Text.Json;
using ProgrammePulse.Models.AgentActivity;
using ProgrammePulse.Services.AgentActivity;
using ProgrammePulse.Services.Integrations;

namespace ProgrammePulse.Tests.AgentActivity;

public sealed class AgentActivityConnectorTests
{
    [Theory]
    [InlineData("https://api.anthropic.com/v1/organizations/analytics/usage", "Anthropic", false)]
    [InlineData("https://api.openai.com/v1/organization/costs", "OpenAI", false)]
    [InlineData("https://api.cursor.com/teams/filtered-usage-events", "Cursor", false)]
    [InlineData("https://api.deepseek.com/user/balance", "DeepSeek", false)]
    [InlineData("https://api.clickup.com/api/v2/team", "ClickUp", true)]
    public void Server_outbound_policy_no_longer_allows_direct_ai_vendor_calls(string url, string provider, bool allowed)
    {
        Assert.Equal(allowed, OutboundEndpointPolicy.IsAllowed(new Uri(url), provider));
    }

    [Fact]
    public async Task Ingest_token_service_hashes_tokens_authenticates_write_scope_and_revokes()
    {
        var tenantId = Guid.NewGuid();
        var repo = new InMemoryAgentActivityRepo();
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.Zero));
        var service = new AgentActivityIngestTokenService(repo, clock);

        var created = await service.CreateTokenAsync(tenantId, "Laptop daily collector", 42);
        Assert.True(created.Succeeded, created.Message);
        Assert.NotNull(created.CreatedToken);
        var raw = created.CreatedToken!.RawToken;
        Assert.StartsWith(AgentActivityIngestTokenService.TokenPrefixMarker, raw, StringComparison.Ordinal);
        Assert.Equal(AgentActivityIngestTokenService.WriteScope, created.CreatedToken.Scope);

        // Raw token must never be stored in the repository — only its SHA-256 hash.
        var stored = Assert.Single(repo.Tokens);
        Assert.NotEqual(raw, stored.TokenHash);
        Assert.DoesNotContain(raw, stored.TokenPrefix);
        Assert.Equal(AgentActivityIngestTokenService.ComputeSha256Hex(raw), stored.TokenHash);

        // Active token authenticates with tenant and write-only scope.
        var auth = await service.AuthenticateWriteTokenAsync(raw);
        Assert.NotNull(auth);
        Assert.Equal(tenantId, auth!.TenantId);
        Assert.Equal(AgentActivityIngestTokenService.WriteScope, auth.Scope);

        // Wrong token is rejected.
        Assert.Null(await service.AuthenticateWriteTokenAsync(raw + "x"));

        // Revoked token is immediately rejected.
        var revoked = await service.RevokeTokenAsync(tenantId, created.CreatedToken.TokenKey);
        Assert.True(revoked.Succeeded);
        Assert.Null(await service.AuthenticateWriteTokenAsync(raw));
    }

    [Fact]
    public async Task Ingest_service_normalises_rows_preserves_nulls_and_produces_stable_ids_for_idempotent_repush()
    {
        var tenantId = Guid.NewGuid();
        var repo = new InMemoryAgentActivityRepo();
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 21, 19, 0, 0, TimeSpan.Zero));
        var service = new AgentActivityIngestService(repo, clock);

        var request = new AgentActivityIngestRequest(
            Source: "anthropic-analytics-api",
            AsOfUtc: new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc),
            Rows:
            [
                new NormalisedUsageRow(
                    Date: "2026-12-20",
                    Vendor: "anthropic",
                    Workspace: "wrkspc_core",
                    Model: "claude-sonnet-4-5",
                    InputTokens: 12000,
                    OutputTokens: 3400,
                    CachedTokens: 50000,
                    Cost: 14.25m,
                    Currency: "USD",
                    Source: "anthropic-analytics-api"),
                new NormalisedUsageRow(
                    Date: "2026-12-20",
                    Vendor: "anthropic",
                    Workspace: null,
                    Model: null,
                    InputTokens: 500,
                    OutputTokens: null,
                    CachedTokens: null,
                    Cost: null,
                    Currency: null,
                    Source: null)
            ]);

        var (firstResp, firstErrors) = await service.IngestAsync(tenantId, request);
        Assert.Empty(firstErrors);
        Assert.NotNull(firstResp);
        Assert.Equal(2, firstResp!.RunsUpserted);
        Assert.Equal(2, firstResp.CostsUpserted);

        // Re-push the exact same period: stable external IDs must match identically so SQL upserts without double-counting.
        var (secondResp, secondErrors) = await service.IngestAsync(tenantId, request);
        Assert.Empty(secondErrors);
        Assert.NotNull(secondResp);

        var firstDoc = repo.SavedImports[0].Document;
        var secondDoc = repo.SavedImports[1].Document;
        Assert.Equal(
            firstDoc.Runs.Select(r => r.ExternalId).OrderBy(x => x),
            secondDoc.Runs.Select(r => r.ExternalId).OrderBy(x => x));
        Assert.Equal(
            firstDoc.Costs.Select(c => c.ExternalId).OrderBy(x => x),
            secondDoc.Costs.Select(c => c.ExternalId).OrderBy(x => x));

        // Verify normalised fields and null preservation.
        var fullCost = Assert.Single(firstDoc.Costs, c => c.Workspace == "wrkspc_core");
        Assert.Equal(12000, fullCost.InputTokens);
        Assert.Equal(3400, fullCost.OutputTokens);
        Assert.Equal(50000, fullCost.CachedTokens);
        Assert.Equal(14.25m, fullCost.Amount);
        Assert.Equal("USD", fullCost.Currency);
        Assert.Equal("anthropic-analytics-api", fullCost.Source);

        var sparseCost = Assert.Single(firstDoc.Costs, c => c.Workspace is null);
        Assert.Equal(500, sparseCost.InputTokens);
        Assert.Null(sparseCost.OutputTokens);
        Assert.Null(sparseCost.CachedTokens);
        Assert.Null(sparseCost.Amount);
        Assert.Null(sparseCost.Currency);
    }

    [Fact]
    public void Ingest_service_rejects_invalid_dates_negative_values_and_bad_currencies()
    {
        var req = new AgentActivityIngestRequest(
            "test",
            null,
            [
                new NormalisedUsageRow("20-12-2026", "anthropic", null, "claude-sonnet-4-5", 10, 10, null, 1m, "USD", null),
                new NormalisedUsageRow("2026-12-20", "anthropic", null, "claude-sonnet-4-5", -5, 10, null, 1m, "USD", null),
                new NormalisedUsageRow("2026-12-20", "anthropic", null, "claude-sonnet-4-5", 10, 10, null, 1m, "DOLLARS", null)
            ]);

        var (doc, errors) = AgentActivityIngestService.BuildDocument(req, DateTime.UtcNow);
        Assert.Null(doc);
        Assert.Equal(3, errors.Count);
    }

    [Fact]
    public void Importers_handle_amazon_bedrock_ergo_opencode_cline_aider_claude_codex_gemini_and_deepseek_and_drop_prompts()
    {
        // 1. AWS CUR CSV for Amazon Bedrock (Amazon Ergo)
        const string awsCurCsv = """
        line_item_product_code,line_item_usage_start_date,line_item_usage_type,line_item_line_item_description,line_item_unblended_cost,line_item_currency_code,product_model
        AmazonBedrock,2026-12-20T00:00:00Z,USE1-InputTokenCount-Ergo,Amazon Ergo input tokens,1.25,USD,amazon.ergo-v1
        """;
        var awsRes = AgentActivityVendorImportParser.ParseAuto(awsCurCsv, "aws-cur.csv");
        Assert.True(awsRes.IsValid, string.Join("; ", awsRes.Errors));
        Assert.Equal("Amazon Bedrock", Assert.Single(awsRes.Document!.Runs).Tool);
        Assert.Equal("amazon.ergo-v1", Assert.Single(awsRes.Document.Runs).Model);

        // 2. Amazon Bedrock Model Invocation Logs JSONL (drops inputBodyJson / outputBodyJson)
        const string bedrockJsonl = """
        {"timestamp":"2026-12-20T14:00:00Z","modelId":"amazon.ergo-v1","operation":"Converse","requestId":"req-ergo-1","input":{"inputTokenCount":5000,"inputBodyJson":{"prompt":"SECRET BEDROCK PROMPT"}},"output":{"outputTokenCount":1200,"outputBodyJson":{"text":"SECRET BEDROCK OUTPUT"}}}
        """;
        var bLogRes = AgentActivityVendorImportParser.ParseAuto(bedrockJsonl, "bedrock-invocations.jsonl");
        Assert.True(bLogRes.IsValid, string.Join("; ", bLogRes.Errors));
        Assert.Equal("amazon.ergo-v1", Assert.Single(bLogRes.Document!.Runs).Model);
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

        // 6. Claude Code JSONL + Gemini CSV + DeepSeek CSV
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

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class InMemoryAgentActivityRepo : IAgentActivityRepository
    {
        public sealed class TokenRow
        {
            public Guid TenantId { get; init; }
            public Guid TokenKey { get; init; }
            public string Label { get; init; } = "";
            public string TokenPrefix { get; init; } = "";
            public string TokenHash { get; init; } = "";
            public string Scope { get; init; } = "";
            public DateTime CreatedAtUtc { get; init; }
            public DateTime? LastUsedAtUtc { get; set; }
            public DateTime? RevokedAtUtc { get; set; }
        }

        public List<(Guid TenantId, string FileName, AgentActivityDocument Document)> SavedImports { get; } = [];
        public List<TokenRow> Tokens { get; } = [];

        public Task SaveImportAsync(Guid tenantId, Guid importKey, string fileName, AgentActivityDocument document, int? memberId, DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            SavedImports.Add((tenantId, fileName, document));
            return Task.CompletedTask;
        }

        public Task<AgentActivityData> ReadAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(AgentActivityData.Empty);

        public Task CreateIngestTokenAsync(Guid tenantId, Guid tokenKey, string label, string tokenPrefix, string tokenHash, string scope, int? createdByMemberId, DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            Tokens.Add(new TokenRow
            {
                TenantId = tenantId, TokenKey = tokenKey, Label = label, TokenPrefix = tokenPrefix,
                TokenHash = tokenHash, Scope = scope, CreatedAtUtc = nowUtc
            });
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AgentActivityIngestTokenSummary>> ListIngestTokensAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentActivityIngestTokenSummary>>(
                Tokens.Where(t => t.TenantId == tenantId)
                    .Select(t => new AgentActivityIngestTokenSummary(t.TokenKey, t.Label, t.TokenPrefix, t.Scope, t.CreatedAtUtc, t.LastUsedAtUtc, t.RevokedAtUtc))
                    .ToList());

        public Task<bool> RevokeIngestTokenAsync(Guid tenantId, Guid tokenKey, DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            var found = Tokens.FirstOrDefault(t => t.TenantId == tenantId && t.TokenKey == tokenKey && t.RevokedAtUtc is null);
            if (found is null) return Task.FromResult(false);
            found.RevokedAtUtc = nowUtc;
            return Task.FromResult(true);
        }

        public Task<(Guid TenantId, Guid TokenKey, string TokenHash, string Scope)?> FindActiveIngestTokenByHashAsync(string tokenHash, CancellationToken cancellationToken = default)
        {
            var found = Tokens.FirstOrDefault(t => t.TokenHash == tokenHash && t.RevokedAtUtc is null);
            return Task.FromResult<(Guid, Guid, string, string)?>(found is null ? null : (found.TenantId, found.TokenKey, found.TokenHash, found.Scope));
        }

        public Task TouchIngestTokenLastUsedAsync(Guid tenantId, Guid tokenKey, DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            var found = Tokens.FirstOrDefault(t => t.TokenKey == tokenKey);
            if (found is not null) found.LastUsedAtUtc = nowUtc;
            return Task.CompletedTask;
        }
    }
}
