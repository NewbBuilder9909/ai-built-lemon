using Microsoft.Extensions.DependencyInjection;
using ProgrammePulse.Migrations.AgentActivity;
using ProgrammePulse.Services.AgentActivity;
using ProgrammePulse.Services.Integrations;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Notifications;

namespace ProgrammePulse.Composers;

/// <summary>Agent activity proof of concept: its own migration plan, repository, import and vendor connectors.</summary>
public sealed class AgentActivityComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.Services.AddScoped<IAgentActivityRepository, AgentActivityRepository>();
        builder.Services.AddScoped<IAgentActivityImportService, AgentActivityImportService>();
        builder.Services.AddScoped<IAgentActivityQueryService, AgentActivityQueryService>();
        builder.Services.AddSingleton<IAgentActivityCredentialProtector, AgentActivityCredentialProtector>();

        builder.Services.AddHttpClient<AnthropicAgentActivityClient>(c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(OutboundEndpointPolicy.CreateHandler);
        builder.Services.AddHttpClient<CursorAgentActivityClient>(c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(OutboundEndpointPolicy.CreateHandler);
        builder.Services.AddHttpClient<OpenAiAgentActivityClient>(c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(OutboundEndpointPolicy.CreateHandler);
        builder.Services.AddHttpClient<DeepSeekAgentActivityClient>(c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(OutboundEndpointPolicy.CreateHandler);

        builder.Services.AddTransient<IAgentActivityVendorClient>(sp => sp.GetRequiredService<AnthropicAgentActivityClient>());
        builder.Services.AddTransient<IAgentActivityVendorClient>(sp => sp.GetRequiredService<CursorAgentActivityClient>());
        builder.Services.AddTransient<IAgentActivityVendorClient>(sp => sp.GetRequiredService<OpenAiAgentActivityClient>());
        builder.Services.AddTransient<IAgentActivityVendorClient>(sp => sp.GetRequiredService<DeepSeekAgentActivityClient>());
        builder.Services.AddTransient<IAgentActivityVendorClientRegistry, AgentActivityVendorClientRegistry>();
        builder.Services.AddScoped<IAgentActivityConnectorService, AgentActivityConnectorService>();

        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, AgentActivityMigrationStartupHandler>();
    }
}
