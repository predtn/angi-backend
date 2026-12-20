using ANGI.Application.Common.Interfaces.Repositories.Roadmap;
using ANGI.Application.Common.Models.Roadmap;
using ANGI.Infrastructure.Persistences.Repositories.Roadmap;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ANGI.Infrastructure.Services.Roadmap;

/// <summary>Centralizes Infrastructure-layer registration for the Roadmap module.</summary>
public static class RoadmapInfrastructureModule
{
    /// <summary>Registers roadmap persistence and the RM-10 generation worker.</summary>
    public static IServiceCollection AddRoadmapInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<IRoadmapRepository, RoadmapRepository>();
        services.AddScoped<IRoadmapGenerationRepository, RoadmapGenerationRepository>();
        services.AddOptions<RoadmapGenerationSettings>().Bind(configuration.GetSection(RoadmapGenerationSettings.SectionName));
        services.AddSingleton(provider =>
        {
            var settings = provider.GetRequiredService<IOptions<RoadmapGenerationSettings>>().Value;
            return new RoadmapClusterOptions(
                settings.ClusterRadiusKm > 0 ? settings.ClusterRadiusKm : RoadmapGenerationSettings.DefaultClusterRadiusKm,
                settings.NextDayKm > 0 ? settings.NextDayKm : RoadmapGenerationSettings.DefaultNextDayKm);
        });
        services.AddHostedService<RoadmapGenerationWorker>();
        return services;
    }
}
