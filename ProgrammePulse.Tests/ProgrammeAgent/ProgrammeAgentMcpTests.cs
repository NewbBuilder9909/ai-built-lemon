using System.Text.Json;
using ProgrammePulse.Models.ProgrammeAgent;
using ProgrammePulse.Services.ProgrammeAgent;

namespace ProgrammePulse.Tests.ProgrammeAgent;

public sealed class ProgrammeAgentMcpTests
{
    private sealed class InMemoryMcpTokenRepository : IProgrammeAgentMcpTokenRepository
    {
        private sealed record Row(
            Guid TenantId,
            Guid TokenKey,
            string Label,
            string TokenPrefix,
            string TokenHash,
            string Scope,
            bool IncludeCommercials,
            DateTime CreatedAtUtc,
            DateTime? LastUsedAtUtc,
            DateTime? RevokedAtUtc);

        private readonly List<Row> _rows = [];

        public Task CreateTokenAsync(
            Guid tenantId, Guid tokenKey, string label, string tokenPrefix, string tokenHash,
            string scope, bool includeCommercials, int? createdByMemberId, DateTime nowUtc,
            CancellationToken cancellationToken = default)
        {
            _rows.Add(new Row(tenantId, tokenKey, label, tokenPrefix, tokenHash, scope, includeCommercials, nowUtc, null, null));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ProgrammeAgentMcpTokenSummary>> ListTokensAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProgrammeAgentMcpTokenSummary>>(
                _rows.Where(r => r.TenantId == tenantId)
                    .OrderByDescending(r => r.CreatedAtUtc)
                    .Select(r => new ProgrammeAgentMcpTokenSummary(r.TokenKey, r.Label, r.TokenPrefix, r.Scope, r.IncludeCommercials, r.CreatedAtUtc, r.LastUsedAtUtc, r.RevokedAtUtc))
                    .ToList());

        public Task<bool> RevokeTokenAsync(Guid tenantId, Guid tokenKey, DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            var idx = _rows.FindIndex(r => r.TenantId == tenantId && r.TokenKey == tokenKey && r.RevokedAtUtc is null);
            if (idx < 0) return Task.FromResult(false);
            _rows[idx] = _rows[idx] with { RevokedAtUtc = nowUtc };
            return Task.FromResult(true);
        }

        public Task<(Guid TenantId, Guid TokenKey, string TokenHash, string Scope, bool IncludeCommercials)?> FindActiveTokenByHashAsync(
            string tokenHash, CancellationToken cancellationToken = default)
        {
            var row = _rows.FirstOrDefault(r => r.TokenHash == tokenHash && r.RevokedAtUtc is null);
            return Task.FromResult<(Guid, Guid, string, string, bool)?>(
                row is null ? null : (row.TenantId, row.TokenKey, row.TokenHash, row.Scope, row.IncludeCommercials));
        }

        public Task TouchTokenLastUsedAsync(Guid tenantId, Guid tokenKey, DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            var idx = _rows.FindIndex(r => r.TenantId == tenantId && r.TokenKey == tokenKey);
            if (idx >= 0) _rows[idx] = _rows[idx] with { LastUsedAtUtc = nowUtc };
            return Task.CompletedTask;
        }
    }

    private sealed class StubQueryService : IProgrammeAgentQueryService
    {
        public Task<McpProgrammeOverviewResult> GetProgrammeOverviewAsync(Guid tenantId, bool includeCommercials, CancellationToken cancellationToken = default) =>
            Task.FromResult(new McpProgrammeOverviewResult(
                new DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc),
                includeCommercials,
                includeCommercials ? null : ProgrammeAgentQueryService.CommercialsExcludedNote,
                "UseWithCaveats",
                "Some items lack estimates.",
                10,
                42.5m,
                [
                    new McpProgrammeSummary(
                        Guid.Parse("11111111-1111-1111-1111-111111111111"),
                        "Northstar Core",
                        1, 2, 10, 4, 1, 2, 40,
                        "Attention", "2 overdue items",
                        includeCommercials ? new McpProgrammeBudgetInfo(50000m, "GBP", 12500m, 25m, 3m, 0m) : null)
                ],
                [
                    new McpProjectSummary(
                        Guid.Parse("22222222-2222-2222-2222-222222222222"),
                        Guid.Parse("11111111-1111-1111-1111-111111111111"),
                        "Northstar Core",
                        "Payments Modernisation",
                        "PAY-1",
                        10, 4, 1, 2, 40,
                        "UseWithCaveats", 1, 2)
                ],
                [],
                2, 1, 1, 1,
                new McpAgentOverviewSummary(
                    true, 5, 1, 3, 2, 1, 12000,
                    includeCommercials ? [new McpMoneyFigure(18.50m, "GBP")] : null,
                    4, ["claude-sonnet-4-5", "amazon.ergo-v1"]),
                includeCommercials
                    ? ["No monetised outcome baseline."]
                    : [ProgrammeAgentQueryService.CommercialsExcludedNote, "No monetised outcome baseline."]));

        public Task<McpProjectDetailResult> GetProjectDetailAsync(Guid tenantId, string projectQuery, bool includeCommercials, CancellationToken cancellationToken = default) =>
            Task.FromResult(new McpProjectDetailResult(
                true, null, null,
                new DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc),
                includeCommercials,
                includeCommercials ? null : ProgrammeAgentQueryService.CommercialsExcludedNote,
                Guid.Parse("22222222-2222-2222-2222-222222222222"),
                "Payments Modernisation",
                "Core payments rewrite",
                "PAY-1",
                Guid.Parse("11111111-1111-1111-1111-111111111111"),
                "Northstar Core",
                10, 4, 3, 1, 2, 40,
                [], [], [], [],
                "UseWithCaveats", 1, 2, [],
                new McpLinkedAgentActivity(
                    2, 2, 1, 1, ["Anthropic"], ["claude-sonnet-4-5"],
                    4000, 1000, 500, 5500,
                    includeCommercials ? [new McpMoneyFigure(6.25m, "GBP")] : null,
                    2, 2, "Matched only where explicitly stated."),
                includeCommercials
                    ? new McpProjectFinancials("Programme-level budget", new McpProgrammeBudgetInfo(50000m, "GBP", 12500m, 25m, 3m, 0m), [new McpMoneyFigure(6.25m, "GBP")])
                    : null,
                null,
                "NotCalculable",
                ["No monetised outcome or value-realisation baseline is recorded in AssayerHQ for this project."]));

        public Task<McpAgentSpendAndUsageResult> GetAgentSpendAndUsageAsync(Guid tenantId, bool includeCommercials, CancellationToken cancellationToken = default) =>
            Task.FromResult(new McpAgentSpendAndUsageResult(
                new DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc),
                includeCommercials,
                includeCommercials ? null : ProgrammeAgentQueryService.CommercialsExcludedNote,
                true, 2, new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc),
                5, 1, 3, 2, 40m,
                8000, 3000, 1000, 12000,
                includeCommercials ? [new McpMoneyFigure(18.50m, "GBP")] : null,
                4, 1,
                [new McpAgentToolBreakdown("Anthropic", 3, 3, 2, 1, 1, 7000, includeCommercials ? [new McpMoneyFigure(11.00m, "GBP")] : null)],
                [new McpAgentModelBreakdown("amazon.ergo-v1", true, 2, "Amazon Bedrock", 4000, 1000, 0, 5000, includeCommercials ? [new McpMoneyFigure(7.50m, "GBP")] : null)],
                [new McpAgentWorkspaceBreakdown("northstar-core", 4, 8000, 3000, 1000, 12000, includeCommercials ? [new McpMoneyFigure(18.50m, "GBP")] : null)],
                2, 1, 1, 1,
                [new McpUnreviewedMergeItem("R-02", "Anthropic", "claude-sonnet-4-5", "PAY-1", ["PR #42"])],
                []));

        public Task<McpProgrammeEvidenceGapsResult> GetProgrammeEvidenceGapsAsync(Guid tenantId, bool includeCommercials, CancellationToken cancellationToken = default) =>
            Task.FromResult(new McpProgrammeEvidenceGapsResult(
                new DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc),
                includeCommercials,
                includeCommercials ? null : ProgrammeAgentQueryService.CommercialsExcludedNote,
                "UseWithCaveats",
                "Some items lack estimates.",
                [],
                [],
                [new McpCommercialOrRoiGap("missing-outcome-baseline", "ROI", "No monetised outcome baseline recorded", "ROI requires an external baseline.")]));
    }

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    [Fact]
    public async Task Token_lifecycle_hashes_verifies_scopes_and_revokes_cleanly()
    {
        var repo = new InMemoryMcpTokenRepository();
        var clock = new FixedTimeProvider(new DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc));
        var svc = new ProgrammeAgentMcpTokenService(repo, clock);
        var tenantId = Guid.NewGuid();

        var readOnly = await svc.CreateTokenAsync(tenantId, "Claude Desktop", includeCommercials: false, memberId: 7);
        Assert.True(readOnly.Succeeded);
        Assert.NotNull(readOnly.CreatedToken);
        Assert.StartsWith("asq_mcp_", readOnly.CreatedToken!.RawToken);
        Assert.Equal(ProgrammeAgentMcpTokenService.ReadScope, readOnly.CreatedToken.Scope);
        Assert.False(readOnly.CreatedToken.IncludeCommercials);

        var withCommercials = await svc.CreateTokenAsync(tenantId, "Exec Review", includeCommercials: true, memberId: 7);
        Assert.True(withCommercials.Succeeded);
        Assert.Equal(ProgrammeAgentMcpTokenService.ReadCommercialsScope, withCommercials.CreatedToken!.Scope);
        Assert.True(withCommercials.CreatedToken.IncludeCommercials);

        var auth1 = await svc.AuthenticateReadTokenAsync(readOnly.CreatedToken.RawToken);
        Assert.NotNull(auth1);
        Assert.Equal(tenantId, auth1!.TenantId);
        Assert.False(auth1.IncludeCommercials);
        Assert.Equal(ProgrammeAgentMcpTokenService.ReadScope, auth1.Scope);

        var auth2 = await svc.AuthenticateReadTokenAsync(withCommercials.CreatedToken.RawToken);
        Assert.NotNull(auth2);
        Assert.True(auth2!.IncludeCommercials);
        Assert.Equal(ProgrammeAgentMcpTokenService.ReadCommercialsScope, auth2.Scope);

        Assert.Null(await svc.AuthenticateReadTokenAsync("asq_ing_1234567890123456789012345"));
        Assert.Null(await svc.AuthenticateReadTokenAsync("asq_mcp_invalid_token_value_123456"));
        Assert.Null(await svc.AuthenticateReadTokenAsync(""));
        Assert.Null(await svc.AuthenticateReadTokenAsync(null));

        var tooLong = await svc.CreateTokenAsync(tenantId, new string('x', 129), false, 7);
        Assert.False(tooLong.Succeeded);

        var revoke = await svc.RevokeTokenAsync(tenantId, readOnly.CreatedToken.TokenKey);
        Assert.True(revoke.Succeeded);
        Assert.Null(await svc.AuthenticateReadTokenAsync(readOnly.CreatedToken.RawToken));

        var revokeAgain = await svc.RevokeTokenAsync(tenantId, readOnly.CreatedToken.TokenKey);
        Assert.False(revokeAgain.Succeeded);
    }

    [Fact]
    public async Task Mcp_handler_supports_initialize_notification_ping_tools_and_prompts()
    {
        var handler = new ProgrammeAgentMcpHandler(new StubQueryService());
        var readToken = new AuthenticatedMcpToken(Guid.NewGuid(), Guid.NewGuid(), ProgrammeAgentMcpTokenService.ReadScope, false);

        var init = await handler.HandleAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""", readToken);
        Assert.False(init.IsNotification);
        using (var doc = JsonDocument.Parse(init.ResponseJson!))
        {
            Assert.Equal("2.0", doc.RootElement.GetProperty("jsonrpc").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("id").GetInt32());
            var result = doc.RootElement.GetProperty("result");
            Assert.Equal(ProgrammeAgentMcpHandler.ProtocolVersion, result.GetProperty("protocolVersion").GetString());
            Assert.Equal(ProgrammeAgentMcpHandler.ServerName, result.GetProperty("serverInfo").GetProperty("name").GetString());
        }

        var notif = await handler.HandleAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", readToken);
        Assert.True(notif.IsNotification);
        Assert.Null(notif.ResponseJson);

        var ping = await handler.HandleAsync("""{"jsonrpc":"2.0","id":"p-1","method":"ping"}""", readToken);
        Assert.False(ping.IsNotification);
        using (var doc = JsonDocument.Parse(ping.ResponseJson!))
        {
            Assert.Equal("p-1", doc.RootElement.GetProperty("id").GetString());
            Assert.Equal(JsonValueKind.Object, doc.RootElement.GetProperty("result").ValueKind);
        }

        var list = await handler.HandleAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", readToken);
        using (var doc = JsonDocument.Parse(list.ResponseJson!))
        {
            var tools = doc.RootElement.GetProperty("result").GetProperty("tools");
            var names = tools.EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
            Assert.Contains("get_programme_overview", names);
            Assert.Contains("get_project_detail", names);
            Assert.Contains("get_agent_spend_and_usage", names);
            Assert.Contains("get_programme_evidence_gaps", names);
            Assert.All(tools.EnumerateArray(), t =>
            {
                Assert.True(t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
                Assert.False(t.GetProperty("annotations").GetProperty("destructiveHint").GetBoolean());
            });
        }

        var promptsList = await handler.HandleAsync("""{"jsonrpc":"2.0","id":3,"method":"prompts/list"}""", readToken);
        Assert.Contains("programme_roi_review", promptsList.ResponseJson!);

        var promptGet = await handler.HandleAsync(
            """{"jsonrpc":"2.0","id":4,"method":"prompts/get","params":{"name":"programme_roi_review","arguments":{"focus":"Payments Modernisation"}}}""",
            readToken);
        using (var doc = JsonDocument.Parse(promptGet.ResponseJson!))
        {
            var text = doc.RootElement.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString()!;
            Assert.Contains("Payments Modernisation", text);
            Assert.Contains("get_programme_overview", text);
            Assert.Contains("Never fabricate", text);
        }
    }

    [Fact]
    public async Task Mcp_handler_enforces_commercials_redaction_and_honest_roi_null()
    {
        var handler = new ProgrammeAgentMcpHandler(new StubQueryService());
        var tenantId = Guid.NewGuid();
        var noCommercials = new AuthenticatedMcpToken(tenantId, Guid.NewGuid(), ProgrammeAgentMcpTokenService.ReadScope, false);
        var withCommercials = new AuthenticatedMcpToken(tenantId, Guid.NewGuid(), ProgrammeAgentMcpTokenService.ReadCommercialsScope, true);

        var ovNo = await handler.HandleAsync(
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"get_programme_overview","arguments":{}}}""",
            noCommercials);
        using (var doc = JsonDocument.Parse(ovNo.ResponseJson!))
        {
            var sc = doc.RootElement.GetProperty("result").GetProperty("structuredContent");
            Assert.False(sc.GetProperty("commercialsIncluded").GetBoolean());
            Assert.Equal(JsonValueKind.Null, sc.GetProperty("programmes")[0].GetProperty("budget").ValueKind);
            Assert.Equal(JsonValueKind.Null, sc.GetProperty("agentActivity").GetProperty("totalCosts").ValueKind);
            Assert.Contains("programme_agent:read", sc.GetProperty("commercialsNote").GetString()!);
        }

        var ovYes = await handler.HandleAsync(
            """{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"get_programme_overview","arguments":{}}}""",
            withCommercials);
        using (var doc = JsonDocument.Parse(ovYes.ResponseJson!))
        {
            var sc = doc.RootElement.GetProperty("result").GetProperty("structuredContent");
            Assert.True(sc.GetProperty("commercialsIncluded").GetBoolean());
            Assert.Equal(50000m, sc.GetProperty("programmes")[0].GetProperty("budget").GetProperty("budgetAmount").GetDecimal());
            Assert.Equal(18.50m, sc.GetProperty("agentActivity").GetProperty("totalCosts")[0].GetProperty("amount").GetDecimal());
        }

        var proj = await handler.HandleAsync(
            """{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"get_project_detail","arguments":{"project":"Payments Modernisation"}}}""",
            noCommercials);
        using (var doc = JsonDocument.Parse(proj.ResponseJson!))
        {
            var sc = doc.RootElement.GetProperty("result").GetProperty("structuredContent");
            Assert.Equal(JsonValueKind.Null, sc.GetProperty("roi").ValueKind);
            Assert.Equal("NotCalculable", sc.GetProperty("roiReadiness").GetString());
            Assert.True(sc.GetProperty("missingForRoi").GetArrayLength() > 0);
            Assert.Equal(JsonValueKind.Null, sc.GetProperty("financials").ValueKind);
        }

        var agentNo = await handler.HandleAsync(
            """{"jsonrpc":"2.0","id":13,"method":"tools/call","params":{"name":"get_agent_spend_and_usage","arguments":{}}}""",
            noCommercials);
        using (var doc = JsonDocument.Parse(agentNo.ResponseJson!))
        {
            var sc = doc.RootElement.GetProperty("result").GetProperty("structuredContent");
            Assert.Equal(JsonValueKind.Null, sc.GetProperty("totalCosts").ValueKind);
            Assert.Equal("amazon.ergo-v1", sc.GetProperty("byModel")[0].GetProperty("model").GetString());
            Assert.Equal(JsonValueKind.Null, sc.GetProperty("byModel")[0].GetProperty("costs").ValueKind);
        }
    }

    [Fact]
    public async Task Mcp_handler_returns_standard_jsonrpc_errors_for_invalid_inputs()
    {
        var handler = new ProgrammeAgentMcpHandler(new StubQueryService());
        var token = new AuthenticatedMcpToken(Guid.NewGuid(), Guid.NewGuid(), ProgrammeAgentMcpTokenService.ReadScope, false);

        Assert.Contains("-32700", (await handler.HandleAsync("{not-json", token)).ResponseJson!);
        Assert.Contains("-32700", (await handler.HandleAsync("   ", token)).ResponseJson!);
        Assert.Contains("-32600", (await handler.HandleAsync("""{"jsonrpc":"1.0","id":1,"method":"ping"}""", token)).ResponseJson!);
        Assert.Contains("-32601", (await handler.HandleAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/delete"}""", token)).ResponseJson!);
        Assert.Contains("-32602", (await handler.HandleAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"delete_project"}}""", token)).ResponseJson!);
        Assert.Contains("-32602", (await handler.HandleAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_project_detail","arguments":{}}}""", token)).ResponseJson!);
        Assert.Contains("-32602", (await handler.HandleAsync("""{"jsonrpc":"2.0","id":5,"method":"prompts/get","params":{"name":"nonexistent"}}""", token)).ResponseJson!);
    }
}
