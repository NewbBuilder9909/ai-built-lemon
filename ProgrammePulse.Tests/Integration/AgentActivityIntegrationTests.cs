using System.Net;
using Microsoft.Extensions.DependencyInjection;
using ProgrammePulse.Models.Tenancy;
using ProgrammePulse.Services.AgentActivity;
using ProgrammePulse.Services.Tenancy;
using ProgrammePulse.Tests.Personas;
using Xunit.Abstractions;

namespace ProgrammePulse.Tests.Integration;

/// <summary>
/// Agent activity proof of concept over real SQL and HTTP: the module starts
/// off, an Admin imports the fictional demo, the page shows runs, gaps and
/// (for an Admin) cost, a Team Lead sees the page without cost, a Staff
/// member is refused, and another organisation never sees the data.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public sealed class AgentActivityIntegrationTests(ProgrammePulseWebApplicationFactory factory, ITestOutputHelper output)
{
    private const string NotProduced = "the agent activity page was never exercised.";

    [Fact]
    public async Task The_module_starts_off_and_the_imported_demo_shows_for_this_tenant_only()
    {
        if (!ProgrammePulseWebApplicationFactory.HasDatabaseOrFail(NotProduced, output)) return;

        var tenant = await CreateTenantAsync(switchOn: false);
        var admin = await PersonaSignIn.SignInAsync(factory, await PersonaAsync(NorthstarPersonas.TenantAdmin, tenant));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/staffops/agent-activity")).StatusCode);

        await TestModules.SwitchOnForTestTenantAsync(factory.Services, tenant, ProductModules.AgentActivity);
        var empty = await admin.GetAsync("/staffops/agent-activity");
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        Assert.Contains("No agent activity imported yet", await empty.Content.ReadAsStringAsync());

        using (var scope = factory.Services.CreateScope())
        {
            var import = scope.ServiceProvider.GetRequiredService<IAgentActivityImportService>();
            var first = await import.ImportAsync(tenant, AgentActivityDemo.Json, AgentActivityDemo.FileName, null);
            Assert.True(first.Imported, string.Join("; ", first.Errors));
            var again = await import.ImportAsync(tenant, AgentActivityDemo.Json, AgentActivityDemo.FileName, null);
            Assert.True(again.Imported);
            var repo = scope.ServiceProvider.GetRequiredService<IAgentActivityRepository>();
            var data = await repo.ReadAsync(tenant);
            Assert.Equal(13, data.Runs.Count);
            Assert.Equal(2, data.Imports.Count);
        }

        var html = WebUtility.HtmlDecode(await (await admin.GetAsync("/staffops/agent-activity")).Content.ReadAsStringAsync());
        Assert.Contains("Agent-produced change merged with no review recorded", html);
        Assert.Contains("Reported agent cost", html);
        Assert.Contains("R-02", html);

        var lead = await PersonaSignIn.SignInAsync(factory, await PersonaAsync(NorthstarPersonas.ProjectManager, tenant));
        var leadResponse = await lead.GetAsync("/staffops/agent-activity");
        Assert.Equal(HttpStatusCode.OK, leadResponse.StatusCode);
        var leadHtml = WebUtility.HtmlDecode(await leadResponse.Content.ReadAsStringAsync());
        Assert.Contains("R-02", leadHtml);
        Assert.DoesNotContain("Reported agent cost", leadHtml);
        Assert.DoesNotContain("GBP", leadHtml);
        var leadImport = await lead.GetAsync("/staffops/agent-activity/import");
        output.WriteLine($"lead import: {(int)leadImport.StatusCode} -> {leadImport.Headers.Location}");
        Assert.Equal(HttpStatusCode.Redirect, leadImport.StatusCode);
        Assert.Contains("AccessDenied", leadImport.Headers.Location!.ToString());

        var staff = await PersonaSignIn.SignInAsync(factory, await PersonaAsync(NorthstarPersonas.Developer, tenant));
        var staffResponse = await staff.GetAsync("/staffops/agent-activity");
        output.WriteLine($"staff: {(int)staffResponse.StatusCode} -> {staffResponse.Headers.Location}");
        Assert.Equal(HttpStatusCode.Redirect, staffResponse.StatusCode);
        Assert.Contains("AccessDenied", staffResponse.Headers.Location!.ToString());
        Assert.DoesNotContain("R-02", await staffResponse.Content.ReadAsStringAsync());

        var other = await CreateTenantAsync(switchOn: true);
        var otherAdmin = await PersonaSignIn.SignInAsync(factory, await PersonaAsync(NorthstarPersonas.TenantAdmin, other));
        var otherHtml = await (await otherAdmin.GetAsync("/staffops/agent-activity")).Content.ReadAsStringAsync();
        Assert.Contains("No agent activity imported yet", otherHtml);
        Assert.DoesNotContain("R-02", otherHtml);
    }


    [Fact]
    public async Task Connectors_page_is_admin_only_and_vendor_exports_import_with_tenant_isolation()
    {
        if (!ProgrammePulseWebApplicationFactory.HasDatabaseOrFail(NotProduced, output)) return;

        var tenant = await CreateTenantAsync(switchOn: true);
        var admin = await PersonaSignIn.SignInAsync(factory, await PersonaAsync(NorthstarPersonas.TenantAdmin, tenant));
        var connectorsResp = await admin.GetAsync("/staffops/agent-activity/connectors");
        Assert.Equal(HttpStatusCode.OK, connectorsResp.StatusCode);
        var connectorsHtml = WebUtility.HtmlDecode(await connectorsResp.Content.ReadAsStringAsync());
        Assert.Contains("Anthropic / Claude", connectorsHtml);
        Assert.Contains("Cursor", connectorsHtml);
        Assert.Contains("OpenAI / ChatGPT / Codex", connectorsHtml);
        Assert.Contains("DeepSeek", connectorsHtml);
        Assert.Contains("Google Gemini", connectorsHtml);
        Assert.Contains("Amazon Bedrock (incl. Amazon Ergo)", connectorsHtml);
        Assert.Contains("GitHub Copilot", connectorsHtml);
        Assert.Contains("OpenRouter", connectorsHtml);
        Assert.Contains("xAI / Grok", connectorsHtml);
        Assert.Contains("Windsurf (Codeium)", connectorsHtml);

        var lead = await PersonaSignIn.SignInAsync(factory, await PersonaAsync(NorthstarPersonas.ProjectManager, tenant));
        var leadConnectors = await lead.GetAsync("/staffops/agent-activity/connectors");
        Assert.Equal(HttpStatusCode.Redirect, leadConnectors.StatusCode);
        Assert.Contains("AccessDenied", leadConnectors.Headers.Location!.ToString());

        using (var scope = factory.Services.CreateScope())
        {
            var import = scope.ServiceProvider.GetRequiredService<IAgentActivityImportService>();
            const string geminiCsv = "Service description,SKU description,Usage start time,Project ID,Cost,Currency\nVertex AI,Gemini 2.5 Pro Input Tokens,2026-12-20T00:00:00Z,northstar-ai,4.20,GBP\n";
            var res = await import.ImportAsync(tenant, geminiCsv, "gcp-billing.csv", null);
            Assert.True(res.Imported, string.Join("; ", res.Errors));

            const string claudeJsonl = "{\"sessionId\":\"cc-int-1\",\"type\":\"assistant\",\"timestamp\":\"2026-12-20T09:00:00Z\",\"message\":{\"model\":\"claude-sonnet-4-5\",\"content\":\"NEVER STORE\",\"usage\":{\"input_tokens\":1000,\"output_tokens\":250}}}\n";
            var res2 = await import.ImportAsync(tenant, claudeJsonl, "claude.jsonl", null);
            Assert.True(res2.Imported, string.Join("; ", res2.Errors));

            const string ergoBedrock = "{\"timestamp\":\"2026-12-20T14:00:00Z\",\"modelId\":\"amazon.ergo-v1\",\"operation\":\"Converse\",\"requestId\":\"req-ergo-int\",\"input\":{\"inputTokenCount\":5000,\"inputBodyJson\":{\"prompt\":\"NEVER STORE BEDROCK\"}},\"output\":{\"outputTokenCount\":1200}}\n";
            var res3 = await import.ImportAsync(tenant, ergoBedrock, "bedrock-ergo.jsonl", null);
            Assert.True(res3.Imported, string.Join("; ", res3.Errors));
        }

        var pageHtml = WebUtility.HtmlDecode(await (await admin.GetAsync("/staffops/agent-activity")).Content.ReadAsStringAsync());
        Assert.Contains("Google Gemini", pageHtml);
        Assert.Contains("Claude Code", pageHtml);
        Assert.Contains("4.20 GBP", pageHtml);
        Assert.Contains("amazon.ergo-v1", pageHtml);
        Assert.Contains("By model", pageHtml);
        Assert.DoesNotContain("NEVER STORE", pageHtml);

        var other = await CreateTenantAsync(switchOn: true);
        var otherAdmin = await PersonaSignIn.SignInAsync(factory, await PersonaAsync(NorthstarPersonas.TenantAdmin, other));
        var otherHtml = await (await otherAdmin.GetAsync("/staffops/agent-activity")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("Google Gemini", otherHtml);
    }

    private async Task<Guid> CreateTenantAsync(bool switchOn)
    {
        var key = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ITenantRepository>().CreateAsync(new Tenant
        {
            TenantKey = key, Name = "Agent activity test", ShortCode = "aa-" + key.ToString("N")[..20],
            IsActive = true, CreatedAtUtc = DateTime.UtcNow
        });
        if (switchOn) await TestModules.SwitchOnForTestTenantAsync(factory.Services, key, ProductModules.AgentActivity);
        return key;
    }

    private async Task<PersonaDefinition> PersonaAsync(PersonaDefinition basis, Guid tenant)
    {
        var key = Guid.NewGuid();
        var persona = basis with { StaffKey = key, TenantKey = tenant, Email = $"agents-{key:N}@northstar.test" };
        await new NorthstarPersonaSeeder(factory.Services).SeedAsync([persona]);
        return persona;
    }
}
