using ProgrammePulse.Data.Dtos;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Migrations;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Infrastructure.Migrations;
using Umbraco.Cms.Infrastructure.Migrations.Upgrade;
using Umbraco.Cms.Infrastructure.Scoping;

namespace ProgrammePulse.Migrations.AgentActivity;

/// <summary>Its own plan, so the proof of concept upgrades and fails independently of every other area.</summary>
public sealed class AgentActivityMigrationPlan : MigrationPlan
{
    public AgentActivityMigrationPlan() : base("AgentActivity")
    {
        From(string.Empty)
            .To<AddAgentActivityTables>("2026-12-agentactivity-01")
            .To<AddAgentActivityConnectionsTable>("2026-12-agentactivity-02")
            .To<AddAgentActivityModelAndScopeColumns>("2026-12-agentactivity-03");
    }
}

/// <summary>Creates the AgentActivity tables and their tenant-leading identity indexes. Idempotent.</summary>
public sealed class AddAgentActivityTables(IMigrationContext context) : AsyncMigrationBase(context)
{
    protected override Task MigrateAsync()
    {
        CreateTableIfMissing<AgentActivityImportDto>(AgentActivityImportDto.TableName);
        CreateTableIfMissing<AgentActivityWorkItemDto>(AgentActivityWorkItemDto.TableName);
        CreateTableIfMissing<AgentActivityRunDto>(AgentActivityRunDto.TableName);
        CreateTableIfMissing<AgentActivityInteractionDto>(AgentActivityInteractionDto.TableName);
        CreateTableIfMissing<AgentActivityCostDto>(AgentActivityCostDto.TableName);
        CreateTableIfMissing<AgentActivityArtifactDto>(AgentActivityArtifactDto.TableName);
        CreateTableIfMissing<AgentActivityDecisionDto>(AgentActivityDecisionDto.TableName);

        foreach (var table in new[]
                 {
                     AgentActivityWorkItemDto.TableName, AgentActivityRunDto.TableName, AgentActivityInteractionDto.TableName,
                     AgentActivityCostDto.TableName, AgentActivityArtifactDto.TableName, AgentActivityDecisionDto.TableName
                 })
        {
            CreateUniqueIndexIfMissing($"UX_{table}_identity", table, "([tenantId], [externalId])");
        }

        CreateIndexIfMissing("IX_AgentActivity_Import_tenant_importedAt", AgentActivityImportDto.TableName, "([tenantId], [importedAtUtc])");
        return Task.CompletedTask;
    }

    private void CreateTableIfMissing<TDto>(string tableName)
    {
        if (!SqlSyntax.DoesTableExist(Database, tableName))
        {
            Create.Table<TDto>().Do();
        }
    }

    private void CreateUniqueIndexIfMissing(string indexName, string table, string columns) =>
        Database.Execute(
            $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = '{indexName}' AND object_id = OBJECT_ID('[{table}]')) " +
            $"CREATE UNIQUE NONCLUSTERED INDEX [{indexName}] ON [{table}] {columns}");

    private void CreateIndexIfMissing(string indexName, string table, string columns) =>
        Database.Execute(
            $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = '{indexName}' AND object_id = OBJECT_ID('[{table}]')) " +
            $"CREATE NONCLUSTERED INDEX [{indexName}] ON [{table}] {columns}");
}

/// <summary>Creates the per-tenant vendor connector table. Idempotent.</summary>
public sealed class AddAgentActivityConnectionsTable(IMigrationContext context) : AsyncMigrationBase(context)
{
    protected override Task MigrateAsync()
    {
        if (!SqlSyntax.DoesTableExist(Database, AgentActivityConnectionDto.TableName))
        {
            Create.Table<AgentActivityConnectionDto>().Do();
        }

        Database.Execute(
            $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_AgentActivity_Connection_tenant_provider' AND object_id = OBJECT_ID('[{AgentActivityConnectionDto.TableName}]')) " +
            $"CREATE UNIQUE NONCLUSTERED INDEX [UX_AgentActivity_Connection_tenant_provider] ON [{AgentActivityConnectionDto.TableName}] ([tenantId], [provider])");

        return Task.CompletedTask;
    }
}

/// <summary>Adds nullable model column on AgentActivity_Run and scope column on AgentActivity_Connection. Idempotent.</summary>
public sealed class AddAgentActivityModelAndScopeColumns(IMigrationContext context) : AsyncMigrationBase(context)
{
    protected override Task MigrateAsync()
    {
        Database.Execute(
            $"IF COL_LENGTH('{AgentActivityRunDto.TableName}', 'model') IS NULL " +
            $"ALTER TABLE [{AgentActivityRunDto.TableName}] ADD [model] NVARCHAR(128) NULL;");
        Database.Execute(
            $"IF COL_LENGTH('{AgentActivityConnectionDto.TableName}', 'scope') IS NULL " +
            $"ALTER TABLE [{AgentActivityConnectionDto.TableName}] ADD [scope] NVARCHAR(128) NULL;");
        return Task.CompletedTask;
    }
}

public sealed class AgentActivityMigrationStartupHandler(
    IMigrationPlanExecutor migrationPlanExecutor,
    IScopeProvider scopeProvider,
    IKeyValueService keyValueService) : INotificationAsyncHandler<UmbracoApplicationStartingNotification>
{
    public async Task HandleAsync(UmbracoApplicationStartingNotification notification, CancellationToken cancellationToken)
    {
        var upgrader = new Upgrader(new AgentActivityMigrationPlan());
        await upgrader.ExecuteAsync(migrationPlanExecutor, scopeProvider, keyValueService);
    }

    public async Task HandleAsync(IEnumerable<UmbracoApplicationStartingNotification> notifications, CancellationToken cancellationToken)
    {
        foreach (var notification in notifications)
        {
            await HandleAsync(notification, cancellationToken);
        }
    }
}
