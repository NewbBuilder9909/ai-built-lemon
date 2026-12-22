using ProgrammePulse.Migrations.AgentActivity;
using ProgrammePulse.Services.AgentActivity;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.Notifications;

namespace ProgrammePulse.Composers;

public sealed class AgentActivityComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.Services.AddScoped<IAgentActivityRepository, AgentActivityRepository>();
        builder.Services.AddScoped<IAgentActivityImportService, AgentActivityImportService>();
        builder.Services.AddScoped<IAgentActivityQueryService, AgentActivityQueryService>();
        builder.Services.AddScoped<IAgentActivityIngestTokenService, AgentActivityIngestTokenService>();
        builder.Services.AddScoped<IAgentActivityIngestService, AgentActivityIngestService>();

        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, AgentActivityMigrationStartupHandler>();
    }
}
