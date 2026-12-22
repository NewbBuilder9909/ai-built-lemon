using ProgrammePulse.Data.Dtos;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Migrations;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Infrastructure.Migrations;
using Umbraco.Cms.Infrastructure.Migrations.Upgrade;
using Umbraco.Cms.Infrastructure.Scoping;

namespace ProgrammePulse.Migrations.ProgrammeAgent;

/// <summary>Dedicated migration plan for the read-only Programme Agent MCP tokens table.</summary>
public sealed class ProgrammeAgentMcpMigrationPlan : MigrationPlan
{
    public ProgrammeAgentMcpMigrationPlan() : base("ProgrammeAgentMcp")
    {
        From(string.Empty)
            .To<AddProgrammeAgentMcpTokensTable>("2026-12-programmeagentmcp-01");
    }
}

/// <summary>Creates the ProgrammeAgent_McpToken table and its indexes. Idempotent.</summary>
public sealed class AddProgrammeAgentMcpTokensTable(IMigrationContext context) : AsyncMigrationBase(context)
{
    protected override Task MigrateAsync()
    {
        if (!TableExists(ProgrammeAgentMcpTokenDto.TableName))
        {
            Create.Table<ProgrammeAgentMcpTokenDto>().Do();
        }

        Database.Execute(
            $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ProgrammeAgent_McpToken_hash' AND object_id = OBJECT_ID('[{ProgrammeAgentMcpTokenDto.TableName}]')) " +
            $"CREATE UNIQUE NONCLUSTERED INDEX [UX_ProgrammeAgent_McpToken_hash] ON [{ProgrammeAgentMcpTokenDto.TableName}] ([tokenHash])");

        Database.Execute(
            $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ProgrammeAgent_McpToken_tenant' AND object_id = OBJECT_ID('[{ProgrammeAgentMcpTokenDto.TableName}]')) " +
            $"CREATE NONCLUSTERED INDEX [IX_ProgrammeAgent_McpToken_tenant] ON [{ProgrammeAgentMcpTokenDto.TableName}] ([tenantId], [createdAtUtc])");

        return Task.CompletedTask;
    }
}

public sealed class ProgrammeAgentMcpMigrationStartupHandler(
    IMigrationPlanExecutor migrationPlanExecutor,
    ICoreScopeProvider coreScopeProvider,
    IKeyValueService keyValueService,
    IRuntimeState runtimeState) : INotificationAsyncHandler<UmbracoApplicationStartingNotification>
{
    public async Task HandleAsync(UmbracoApplicationStartingNotification notification, CancellationToken cancellationToken)
    {
        if (runtimeState.Level < Umbraco.Cms.Core.RuntimeLevel.Run) return;
        await new Upgrader(new ProgrammeAgentMcpMigrationPlan())
            .ExecuteAsync(migrationPlanExecutor, coreScopeProvider, keyValueService);
    }
}
