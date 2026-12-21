using ProgrammePulse.Migrations.AgentActivity;
using ProgrammePulse.Services.AgentActivity;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Notifications;

namespace ProgrammePulse.Composers;

/// <summary>Agent activity proof of concept: its own migration plan, repository and import.</summary>
public sealed class AgentActivityComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.Services.AddScoped<IAgentActivityRepository, AgentActivityRepository>();
        builder.Services.AddScoped<IAgentActivityImportService, AgentActivityImportService>();
        builder.Services.AddScoped<IAgentActivityQueryService, AgentActivityQueryService>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, AgentActivityMigrationStartupHandler>();
    }
}
