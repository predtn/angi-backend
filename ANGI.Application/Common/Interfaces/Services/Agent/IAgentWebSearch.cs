using ANGI.Application.Common.Models.Agent;

namespace ANGI.Application.Common.Interfaces.Services.Agent;

/// <summary>
/// Looks up places to eat on the web for one chat turn, within a fixed budget of searches and places, and counts each user's searches per day.
/// The result is reference text only: it never reaches a plan, the catalog or a saved roadmap.
/// </summary>
public interface IAgentWebSearch
{
    /// <summary>The places found, or a result with status limit or failed; never throws for provider problems.</summary>
    Task<AgentWebResult> SearchAsync(AgentWebRequest request, CancellationToken ct);

    /// <summary>Whether a search can run for this user today (set up and under the daily limit), without using one.</summary>
    bool HasSearchLeft(int userId) => true;
}
