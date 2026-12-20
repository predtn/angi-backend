namespace ANGI.Infrastructure.Services.Roadmap;

/// <summary>RM-10 generation settings (project_architecture.md, Configuration).</summary>
public sealed class RoadmapGenerationSettings
{
    public const string SectionName = "RoadmapGeneration";

    /// <summary>Wait between polls when no job is queued.</summary>
    public int PollSeconds { get; set; } = 2;

    /// <summary>Radius tried first around a day's center; it widens to 2, 3 then 5 km while there are fewer restaurants than meals.</summary>
    public double ClusterRadiusKm { get; set; } = DefaultClusterRadiusKm;

    /// <summary>Distance tried first between the centers of consecutive days; it widens to 3 then 5 km, then anywhere, when no area there can fill the day.</summary>
    public double NextDayKm { get; set; } = DefaultNextDayKm;

    public const double DefaultClusterRadiusKm = 1;
    public const double DefaultNextDayKm = 2;
}
