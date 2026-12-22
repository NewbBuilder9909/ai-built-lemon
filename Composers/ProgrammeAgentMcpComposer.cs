using ProgrammePulse.Migrations.ProgrammeAgent;
using ProgrammePulse.Services.ProgrammeAgent;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.Notifications;

namespace ProgrammePulse.Composers;

public sealed class ProgrammeAgentMcpComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.Services.AddScoped<IProgrammeAgentMcpTokenRepository, ProgrammeAgentMcpTokenRepository>();
        builder.Services.AddScoped<IProgrammeAgentMcpTokenService, ProgrammeAgentMcpTokenService>();
        builder.Services.AddScoped<IProgrammeAgentQueryService, ProgrammeAgentQueryService>();
        builder.Services.AddScoped<IProgrammeAgentMcpHandler, ProgrammeAgentMcpHandler>();

        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, ProgrammeAgentMcpMigrationStartupHandler>();
    }
}
