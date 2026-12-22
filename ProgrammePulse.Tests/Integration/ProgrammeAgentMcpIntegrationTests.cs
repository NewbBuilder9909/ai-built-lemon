using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ProgrammePulse.Models.Programme;
using ProgrammePulse.Models.Tenancy;
using ProgrammePulse.Services.AgentActivity;
using ProgrammePulse.Services.ProgrammeAgent;
using ProgrammePulse.Services.ProgrammeOps;
using ProgrammePulse.Services.Tenancy;
using ProgrammePulse.Tests.Personas;
using Xunit.Abstractions;

namespace ProgrammePulse.Tests.Integration;

/// <summary>
/// Read-only Programme Agent MCP proof of concept over real SQL Server and HTTP:
/// Admin-only token UI, full MCP JSON-RPC flow across all four tools and prompt,
/// commercials opt-in redaction, strict tenant isolation, scope isolation
/// (no /staffops/* or /api/agent-activity/ingest access), revocation, and
/// fail-closed module gating.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public sealed class ProgrammeAgentMcpIntegrationTests(ProgrammePulseWebApplicationFactory factory, ITestOutputHelper output)
{
    private const string NotProduced = "the Programme Agent MCP endpoint was never exercised.";

    [Fact]
    public async Task Admin_ui_is_module_gated_and_admin_only()
    {
        if (!ProgrammePulseWebApplicationFactory.HasDatabaseOrFail(NotProduced, output)) return;

        var tenant = await CreateTenantAsync(switchOnMcp: false);
        var admin = await PersonaSignIn.SignInAsync(factory, await PersonaAsync(NorthstarPersonas.TenantAdmin, tenant));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/staffops/programme-agent")).StatusCode);

        await TestModules.SwitchOnForTestTenantAsync(factory.Services, tenant, ProductModules.ProgrammeAgentMcp);
        var ok = await admin.GetAsync("/staffops/programme-agent");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var html = WebUtility.HtmlDecode(await ok.Content.ReadAsStringAsync());
        Assert.Contains("Programme agent (MCP)", html);
        Assert.Contains("/api/programme-agent/mcp", html);
        Assert.Contains("Include commercials", html);
        Assert.Contains("get_programme_overview", html);

        var lead = await PersonaSignIn.SignInAsync(factory, await PersonaAsync(NorthstarPersonas.ProjectManager, tenant));
        var leadResp = await lead.GetAsync("/staffops/programme-agent");
        Assert.Equal(HttpStatusCode.Redirect, leadResp.StatusCode);
        Assert.Contains("AccessDenied", leadResp.Headers.Location!.ToString());

        var dev = await PersonaSignIn.SignInAsync(factory, await PersonaAsync(NorthstarPersonas.Developer, tenant));
        var devResp = await dev.GetAsync("/staffops/programme-agent");
        Assert.Equal(HttpStatusCode.Redirect, devResp.StatusCode);
        Assert.Contains("AccessDenied", devResp.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Mcp_endpoint_serves_combined_data_enforces_commercials_tenant_isolation_scope_and_revocation()
    {
        if (!ProgrammePulseWebApplicationFactory.HasDatabaseOrFail(NotProduced, output)) return;

        var tenantA = await CreateTenantAsync(switchOnMcp: true);
        var tenantB = await CreateTenantAsync(switchOnMcp: true);
        var disabledTenant = await CreateTenantAsync(switchOnMcp: false);

        Guid projectAKey;
        string readOnlyTokenA;
        Guid readOnlyTokenAKey;
        string commercialsTokenA;
        string tokenB;
        string disabledTenantToken;

        using (var scope = factory.Services.CreateScope())
        {
            var progRepo = scope.ServiceProvider.GetRequiredService<IProgrammeRepository>();
            var agentImport = scope.ServiceProvider.GetRequiredService<IAgentActivityImportService>();
            var tokenSvc = scope.ServiceProvider.GetRequiredService<IProgrammeAgentMcpTokenService>();

            projectAKey = await SeedDeliveryAsync(progRepo, tenantA, "Northstar Transformation", "Payments Gateway", "PAY-101", 85000m, "GBP");
            await SeedDeliveryAsync(progRepo, tenantB, "Contoso Confidential", "Secret Project Beta", "SEC-999", 120000m, "USD");

            var demoRes = await agentImport.ImportAsync(tenantA, AgentActivityDemo.Json, AgentActivityDemo.FileName, null);
            Assert.True(demoRes.Imported, string.Join("; ", demoRes.Errors));

            const string ergoBedrock = """{"timestamp":"2026-12-20T14:00:00Z","modelId":"amazon.ergo-v1","operation":"Converse","requestId":"req-ergo-mcp","input":{"inputTokenCount":5000,"inputBodyJson":{"prompt":"NEVER STORE"}},"output":{"outputTokenCount":1200}}""" + "\n";
            var ergoRes = await agentImport.ImportAsync(tenantA, ergoBedrock, "bedrock-ergo.jsonl", null);
            Assert.True(ergoRes.Imported, string.Join("; ", ergoRes.Errors));

            var tA1 = await tokenSvc.CreateTokenAsync(tenantA, "Claude read-only", includeCommercials: false, memberId: null);
            Assert.True(tA1.Succeeded);
            readOnlyTokenA = tA1.CreatedToken!.RawToken;
            readOnlyTokenAKey = tA1.CreatedToken.TokenKey;

            var tA2 = await tokenSvc.CreateTokenAsync(tenantA, "Claude with commercials", includeCommercials: true, memberId: null);
            Assert.True(tA2.Succeeded);
            commercialsTokenA = tA2.CreatedToken!.RawToken;

            var tB = await tokenSvc.CreateTokenAsync(tenantB, "Tenant B client", includeCommercials: true, memberId: null);
            Assert.True(tB.Succeeded);
            tokenB = tB.CreatedToken!.RawToken;

            var tOff = await tokenSvc.CreateTokenAsync(disabledTenant, "Disabled tenant client", includeCommercials: false, memberId: null);
            Assert.True(tOff.Succeeded);
            disabledTenantToken = tOff.CreatedToken!.RawToken;
        }

        // 1. Missing auth -> 401
        using var anonClient = factory.CreateClient(new() { AllowAutoRedirect = false });
        var noAuth = await PostMcpAsync(anonClient, """{"jsonrpc":"2.0","id":1,"method":"initialize"}""");
        Assert.Equal(HttpStatusCode.Unauthorized, noAuth.StatusCode);

        // 2. Module disabled -> 404 even with valid token
        using var disabledClient = CreateBearerClient(disabledTenantToken);
        var disabledResp = await PostMcpAsync(disabledClient, """{"jsonrpc":"2.0","id":1,"method":"initialize"}""");
        Assert.Equal(HttpStatusCode.NotFound, disabledResp.StatusCode);

        // 3. Valid read-only token (IncludeCommercials = false)
        using var readClientA = CreateBearerClient(readOnlyTokenA);

        var initResp = await PostMcpAsync(readClientA, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
        Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
        Assert.Contains("assayerhq-programme-agent", await initResp.Content.ReadAsStringAsync());

        var notifResp = await PostMcpAsync(readClientA, """{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        Assert.Equal(HttpStatusCode.Accepted, notifResp.StatusCode);

        var listResp = await PostMcpAsync(readClientA, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var listBody = await listResp.Content.ReadAsStringAsync();
        Assert.Contains("get_programme_overview", listBody);
        Assert.Contains("get_project_detail", listBody);
        Assert.Contains("get_agent_spend_and_usage", listBody);
        Assert.Contains("get_programme_evidence_gaps", listBody);

        var promptResp = await PostMcpAsync(readClientA, """{"jsonrpc":"2.0","id":3,"method":"prompts/get","params":{"name":"programme_roi_review","arguments":{"focus":"Payments Gateway"}}}""");
        Assert.Equal(HttpStatusCode.OK, promptResp.StatusCode);
        Assert.Contains("Payments Gateway", await promptResp.Content.ReadAsStringAsync());

        // get_programme_overview (without commercials)
        var ovNoResp = await PostMcpAsync(readClientA, """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_programme_overview","arguments":{}}}""");
        Assert.Equal(HttpStatusCode.OK, ovNoResp.StatusCode);
        var ovNoJson = await ovNoResp.Content.ReadAsStringAsync();
        Assert.Contains("Northstar Transformation", ovNoJson);
        Assert.Contains("Payments Gateway", ovNoJson);
        Assert.DoesNotContain("Contoso Confidential", ovNoJson);
        Assert.DoesNotContain("Secret Project Beta", ovNoJson);
        using (var doc = JsonDocument.Parse(ovNoJson))
        {
            var sc = doc.RootElement.GetProperty("result").GetProperty("structuredContent");
            Assert.False(sc.GetProperty("commercialsIncluded").GetBoolean());
            Assert.Equal(JsonValueKind.Null, sc.GetProperty("programmes")[0].GetProperty("budget").ValueKind);
            Assert.Equal(JsonValueKind.Null, sc.GetProperty("agentActivity").GetProperty("totalCosts").ValueKind);
            Assert.True(sc.GetProperty("agentActivity").GetProperty("totalAgentRuns").GetInt32() > 0);
        }

        // get_project_detail (without commercials)
        var projReqJson = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 5,
            method = "tools/call",
            @params = new { name = "get_project_detail", arguments = new { project = projectAKey.ToString() } }
        });
        var projNoResp = await PostMcpAsync(readClientA, projReqJson);
        Assert.Equal(HttpStatusCode.OK, projNoResp.StatusCode);
        using (var doc = JsonDocument.Parse(await projNoResp.Content.ReadAsStringAsync()))
        {
            var sc = doc.RootElement.GetProperty("result").GetProperty("structuredContent");
            Assert.True(sc.GetProperty("found").GetBoolean());
            Assert.Equal("Payments Gateway", sc.GetProperty("projectName").GetString());
            Assert.Equal(JsonValueKind.Null, sc.GetProperty("financials").ValueKind);
            Assert.Equal(JsonValueKind.Null, sc.GetProperty("roi").ValueKind);
            Assert.Equal("NotCalculable", sc.GetProperty("roiReadiness").GetString());
            Assert.True(sc.GetProperty("missingForRoi").GetArrayLength() > 0);
        }

        // get_agent_spend_and_usage (without commercials)
        var agentNoResp = await PostMcpAsync(readClientA, """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"get_agent_spend_and_usage","arguments":{}}}""");
        Assert.Equal(HttpStatusCode.OK, agentNoResp.StatusCode);
        var agentNoJson = await agentNoResp.Content.ReadAsStringAsync();
        Assert.Contains("amazon.ergo-v1", agentNoJson);
        Assert.Contains("R-02", agentNoJson);
        using (var doc = JsonDocument.Parse(agentNoJson))
        {
            var sc = doc.RootElement.GetProperty("result").GetProperty("structuredContent");
            Assert.Equal(JsonValueKind.Null, sc.GetProperty("totalCosts").ValueKind);
        }

        // get_programme_evidence_gaps
        var gapsResp = await PostMcpAsync(readClientA, """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"get_programme_evidence_gaps","arguments":{}}}""");
        Assert.Equal(HttpStatusCode.OK, gapsResp.StatusCode);
        var gapsJson = await gapsResp.Content.ReadAsStringAsync();
        Assert.Contains("missing-outcome-baseline", gapsJson);
        Assert.Contains("commercials-excluded-by-token", gapsJson);

        // 4. Token WITH IncludeCommercials = true returns real budget and AI spend figures
        using var commClientA = CreateBearerClient(commercialsTokenA);
        var ovYesResp = await PostMcpAsync(commClientA, """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"get_programme_overview","arguments":{}}}""");
        Assert.Equal(HttpStatusCode.OK, ovYesResp.StatusCode);
        using (var doc = JsonDocument.Parse(await ovYesResp.Content.ReadAsStringAsync()))
        {
            var sc = doc.RootElement.GetProperty("result").GetProperty("structuredContent");
            Assert.True(sc.GetProperty("commercialsIncluded").GetBoolean());
            Assert.Equal(85000m, sc.GetProperty("programmes")[0].GetProperty("budget").GetProperty("budgetAmount").GetDecimal());
            Assert.Equal("GBP", sc.GetProperty("programmes")[0].GetProperty("budget").GetProperty("budgetCurrency").GetString());
            Assert.True(sc.GetProperty("agentActivity").GetProperty("totalCosts").GetArrayLength() > 0);
        }

        // 5. Tenant isolation: Tenant B sees only Contoso Confidential, never Northstar
        using var clientB = CreateBearerClient(tokenB);
        var ovBResp = await PostMcpAsync(clientB, """{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"get_programme_overview","arguments":{}}}""");
        Assert.Equal(HttpStatusCode.OK, ovBResp.StatusCode);
        var ovBJson = await ovBResp.Content.ReadAsStringAsync();
        Assert.Contains("Contoso Confidential", ovBJson);
        Assert.Contains("Secret Project Beta", ovBJson);
        Assert.DoesNotContain("Northstar Transformation", ovBJson);
        Assert.DoesNotContain("Payments Gateway", ovBJson);

        // 6. Scope isolation: MCP token cannot access /staffops/* or /api/agent-activity/ingest
        var staffAttempt = await commClientA.GetAsync("/staffops/programme-agent");
        Assert.NotEqual(HttpStatusCode.OK, staffAttempt.StatusCode);

        var overviewAttempt = await commClientA.GetAsync("/staffops/overview");
        Assert.NotEqual(HttpStatusCode.OK, overviewAttempt.StatusCode);

        var ingestAttempt = await commClientA.PostAsync(
            "/api/agent-activity/ingest",
            new StringContent("""{"rows":[]}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, ingestAttempt.StatusCode);

        // 7. Revocation immediately invalidates token
        using (var scope = factory.Services.CreateScope())
        {
            var tokenSvc = scope.ServiceProvider.GetRequiredService<IProgrammeAgentMcpTokenService>();
            var rev = await tokenSvc.RevokeTokenAsync(tenantA, readOnlyTokenAKey);
            Assert.True(rev.Succeeded);
        }

        var afterRevoke = await PostMcpAsync(readClientA, """{"jsonrpc":"2.0","id":10,"method":"ping"}""");
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);
    }

    private HttpClient CreateBearerClient(string rawToken)
    {
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rawToken);
        return client;
    }

    private static Task<HttpResponseMessage> PostMcpAsync(HttpClient client, string json) =>
        client.PostAsync("/api/programme-agent/mcp", new StringContent(json, Encoding.UTF8, "application/json"));

    private static async Task<Guid> SeedDeliveryAsync(
        IProgrammeRepository repo,
        Guid tenantId,
        string programmeName,
        string projectName,
        string itemExternalId,
        decimal budgetAmount,
        string budgetCurrency)
    {
        var now = DateTime.UtcNow;
        var prog = await repo.UpsertProgrammeAsync(new Programme
        {
            ProgrammeKey = Guid.NewGuid(),
            TenantId = tenantId,
            Name = programmeName,
            BudgetAmount = budgetAmount,
            BudgetCurrency = budgetCurrency,
            ExternalSource = "demo",
            ExternalId = itemExternalId + "-PROG",
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        }, tenantId);
        var progKey = prog.ProgrammeKey;
        await repo.SetProgrammeBudgetAsync(progKey, budgetAmount, budgetCurrency, tenantId);

        var proj = await repo.UpsertProjectAsync(new Project
        {
            ProjectKey = Guid.NewGuid(),
            TenantId = tenantId,
            ProgrammeKey = progKey,
            Name = projectName,
            ExternalSource = "demo",
            ExternalId = itemExternalId + "-PROJ",
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        }, tenantId);
        var projKey = proj.ProjectKey;

        var ws = await repo.UpsertWorkstreamAsync(new Workstream
        {
            WorkstreamKey = Guid.NewGuid(),
            TenantId = tenantId,
            ProjectKey = projKey,
            Name = "Core Delivery",
            ExternalSource = "demo",
            ExternalId = itemExternalId + "-WS",
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        }, tenantId);
        var wsKey = ws.WorkstreamKey;

        await repo.UpsertWorkItemAsync(new WorkItem
        {
            WorkItemKey = Guid.NewGuid(),
            TenantId = tenantId,
            WorkstreamKey = wsKey,
            Title = "Implement payment ledger",
            Stage = WorkItemLifecycleStage.InProgress,
            DueDateUtc = now.AddDays(-3),
            EstimatedHours = 16m,
            ExternalSource = "demo",
            ExternalId = itemExternalId,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        }, tenantId);

        await repo.UpsertWorkItemAsync(new WorkItem
        {
            WorkItemKey = Guid.NewGuid(),
            TenantId = tenantId,
            WorkstreamKey = wsKey,
            Title = "Go-live readiness milestone",
            Stage = WorkItemLifecycleStage.Ready,
            IsMilestone = true,
            DueDateUtc = now.AddDays(14),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        }, tenantId);

        await repo.UpsertRiskAsync(new Risk
        {
            RiskKey = Guid.NewGuid(),
            TenantId = tenantId,
            ProjectKey = projKey,
            Title = "Third-party sandbox instability",
            Severity = SeverityLevel.High,
            Status = RiskStatus.Open,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        }, tenantId);

        await repo.UpsertIssueAsync(new Issue
        {
            IssueKey = Guid.NewGuid(),
            TenantId = tenantId,
            ProjectKey = projKey,
            Title = "Settlement webhook retries",
            Severity = SeverityLevel.Medium,
            Status = IssueStatus.Open,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        }, tenantId);

        return projKey;
    }

    private async Task<Guid> CreateTenantAsync(bool switchOnMcp)
    {
        var key = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ITenantRepository>().CreateAsync(new Tenant
        {
            TenantKey = key,
            Name = "MCP POC test",
            ShortCode = "mcp-" + key.ToString("N")[..20],
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow
        });
        if (switchOnMcp)
        {
            await TestModules.SwitchOnForTestTenantAsync(factory.Services, key, ProductModules.ProgrammeAgentMcp);
        }
        return key;
    }

    private async Task<PersonaDefinition> PersonaAsync(PersonaDefinition basis, Guid tenant)
    {
        var key = Guid.NewGuid();
        var persona = basis with { StaffKey = key, TenantKey = tenant, Email = $"mcp-{key:N}@northstar.test" };
        await new NorthstarPersonaSeeder(factory.Services).SeedAsync([persona]);
        return persona;
    }
}
