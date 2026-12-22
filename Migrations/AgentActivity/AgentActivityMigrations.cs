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
            .To<AddAgentActivityModelAndScopeColumns>("2026-12-agentactivity-03")
            .To<SwitchToLocalCollectorAndIngestTokens>("2026-12-agentactivity-04");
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
        if (!TableExists(tableName)) Create.Table<TDto>().Do();
    }

    private void CreateUniqueIndexIfMissing(string indexName, string tableName, string columns) =>
        Database.Execute(
            $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = '{indexName}' AND object_id = OBJECT_ID('[{tableName}]')) " +
            $"CREATE UNIQUE NONCLUSTERED INDEX [{indexName}] ON [{tableName}] {columns}");

    private void CreateIndexIfMissing(string indexName, string tableName, string columns) =>
        Database.Execute(
            $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = '{indexName}' AND object_id = OBJECT_ID('[{tableName}]')) " +
            $"CREATE NONCLUSTERED INDEX [{indexName}] ON [{tableName}] {columns}");
}

/// <summary>Historical migration step kept for databases upgrading from 01 -> 04. Superseded by step 04.</summary>
public sealed class AddAgentActivityConnectionsTable(IMigrationContext context) : AsyncMigrationBase(context)
{
    protected override Task MigrateAsync() => Task.CompletedTask;
}

/// <summary>Adds nullable model column on AgentActivity_Run. Idempotent.</summary>
public sealed class AddAgentActivityModelAndScopeColumns(IMigrationContext context) : AsyncMigrationBase(context)
{
    protected override Task MigrateAsync()
    {
        Database.Execute(
            $"IF COL_LENGTH('{AgentActivityRunDto.TableName}', 'model') IS NULL " +
            $"ALTER TABLE [{AgentActivityRunDto.TableName}] ADD [model] NVARCHAR(128) NULL;");
        return Task.CompletedTask;
    }
}

/// <summary>
/// Removes server-side vendor credential storage (AgentActivity_Connection),
/// adds the hashed write-only ingest token table (AgentActivity_IngestToken),
/// and adds normalised cost columns (cachedTokens, workspace, source) on AgentActivity_Cost.
/// Idempotent.
/// </summary>
public sealed class SwitchToLocalCollectorAndIngestTokens(IMigrationContext context) : AsyncMigrationBase(context)
{
    protected override Task MigrateAsync()
    {
        if (TableExists("AgentActivity_Connection"))
        {
            Database.Execute("DROP TABLE [AgentActivity_Connection];");
        }

        if (!TableExists(AgentActivityIngestTokenDto.TableName))
        {
            Create.Table<AgentActivityIngestTokenDto>().Do();
        }

        Database.Execute(
            $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_AgentActivity_IngestToken_tokenHash' AND object_id = OBJECT_ID('[{AgentActivityIngestTokenDto.TableName}]')) " +
            $"CREATE UNIQUE NONCLUSTERED INDEX [UX_AgentActivity_IngestToken_tokenHash] ON [{AgentActivityIngestTokenDto.TableName}] ([tokenHash])");

        Database.Execute(
            $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentActivity_IngestToken_tenant_createdAt' AND object_id = OBJECT_ID('[{AgentActivityIngestTokenDto.TableName}]')) " +
            $"CREATE NONCLUSTERED INDEX [IX_AgentActivity_IngestToken_tenant_createdAt] ON [{AgentActivityIngestTokenDto.TableName}] ([tenantId], [createdAtUtc])");

        Database.Execute(
            $"IF COL_LENGTH('{AgentActivityCostDto.TableName}', 'cachedTokens') IS NULL " +
            $"ALTER TABLE [{AgentActivityCostDto.TableName}] ADD [cachedTokens] BIGINT NULL;");
        Database.Execute(
            $"IF COL_LENGTH('{AgentActivityCostDto.TableName}', 'workspace') IS NULL " +
            $"ALTER TABLE [{AgentActivityCostDto.TableName}] ADD [workspace] NVARCHAR(128) NULL;");
        Database.Execute(
            $"IF COL_LENGTH('{AgentActivityCostDto.TableName}', 'source') IS NULL " +
            $"ALTER TABLE [{AgentActivityCostDto.TableName}] ADD [source] NVARCHAR(64) NULL;");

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
