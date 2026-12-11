using ANGI.Application.Common.Models.Discovery;
using ANGI.Domain.Entities;

namespace ANGI.Application.Common.Interfaces.Repositories.Discovery;

/// <summary>Defines the public dish reads of the Discovery module.</summary>
public interface IDishRepository
{
    /// <summary>
    /// Loads an active dish of a verified, visible, not deleted restaurant with its cover, tags, images and the
    /// restaurant's cover and business hours (DISH-02). Null when the dish does not exist or is not public.
    /// </summary>
    Task<Dish?> GetPublicDetailAsync(int dishId, CancellationToken ct);

    /// <summary>
    /// Returns the ids of at most <paramref name="maxCount"/> candidate dishes for reco, sorted by restaurant rating, then
    /// dish like_count, both descending (DISH-01, query A1).
    /// </summary>
    Task<IReadOnlyList<int>> GetCandidateIdsAsync(DishCandidateFilter filter, int maxCount, CancellationToken ct);

    /// <summary>Counts every candidate dish the filter matches, without the bound; the Agent trace uses it to show what one condition removed.</summary>
    Task<int> CountCandidatesAsync(DishCandidateFilter filter, CancellationToken ct);

    /// <summary>Marks a DISH-03 roll as Added; it is saved with the unit of work.</summary>
    void AddRoll(DishRoll roll);

    /// <summary>
    /// Returns at most <paramref name="limit"/> candidate dishes for the home trending block (HOME-01): most likes since
    /// <paramref name="since"/>, then like_count, then restaurant rating, so dishes without recent likes complete the list.
    /// </summary>
    /// <param name="province">Case-insensitive substring of the restaurant province, or null.</param>
    Task<IReadOnlyList<int>> GetTrendingIdsAsync(string? province, DateTime since, int limit, CancellationToken ct);

    /// <summary>
    /// Loads the dishes of a page with what a DishCard shows, keeping only those still candidates (a dish hidden or sold
    /// out since the list was ranked is left out). Order is not guaranteed.
    /// </summary>
    Task<IReadOnlyList<Dish>> GetCardDishesAsync(IReadOnlyCollection<int> dishIds, CancellationToken ct);

    /// <summary>
    /// Reads, without changing it, the active taste vector reco keeps for each dish (12 ontology dimensions, values 0 to 1), so the Agent can bring forward
    /// the dishes of a light or medium level the user named. A dish without a ready vector is left out; empty when reco's table is missing or the backend's database role may not read it.
    /// </summary>
    Task<IReadOnlyDictionary<int, double[]>> GetTasteVectorsAsync(IReadOnlyCollection<int> dishIds, CancellationToken ct);
}
