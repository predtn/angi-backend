using System.Text.Json;
using System.Text.Json.Serialization;
using ANGI.Domain.Entities;
using ANGI.Domain.Enums;
using ANGI.Application.Services.Agent.Constraints;
using ANGI.Application.Services.Agent.Conversation;

namespace ANGI.Application.Common.Models.Agent;

/// <summary>Versioned trip constraints; chat notes never change long-term taste or feedback.</summary>
public sealed record AgentState
{
    public int SchemaVersion { get; init; } = 1;
    public string? Province { get; init; }
    public short? NumDays { get; init; }
    public string Title { get; init; } = "Lịch trình ẩm thực";
    public DateOnly? StartDate { get; init; }
    public decimal? BudgetAmount { get; init; }
    /// <summary>The user's own words stating a new budget, checked by AgentConstraintGuard and dropped before the state is kept.</summary>
    public string? BudgetQuote { get; init; }
    /// <summary>
    /// The model read this message as asking to stop using the pinned point or its radius ("bỏ bán kính", "tìm cả thành phố"). Without it a state that leaves
    /// the origin out keeps it; it is a one-call signal, cleared before the state is kept.
    /// </summary>
    public bool DropOrigin { get; init; }
    public bool BudgetUnrestricted { get; init; }
    public decimal? MaxPricePerMeal { get; init; }
    public short[] TagIds { get; init; } = [];
    public short[] ExcludeTagIds { get; init; } = [];
    public string OriginMode { get; init; } = "none";
    public decimal? OriginLatitude { get; init; }
    public decimal? OriginLongitude { get; init; }
    public string? OriginLabel { get; init; }
    public decimal? RadiusKm { get; init; }
    public string? Note { get; init; }
    /// <summary>User targets only; the provider may propose these, but never the profile snapshot.</summary>
    public AgentTasteTarget[] TasteTargets { get; init; } = [];
    /// <summary>Day/meal overrides; omitted dimensions inherit the trip and profile.</summary>
    public AgentTasteOverride[] TasteOverrides { get; init; } = [];
    /// <summary>
    /// The model read this message as dropping every earlier taste ("làm lại từ đầu", "chỉ ăn ngọt thôi"). Without it the tastes the model leaves out are kept;
    /// it is a one-call signal, cleared before the state is kept.
    /// </summary>
    public bool TasteReset { get; init; }
    /// <summary>The tastes the model read this message as dropping, each with its reason (avoid or noLongerWanted); a one-call signal, cleared before the state is kept.</summary>
    public AgentTasteRemoval[] TasteRemove { get; init; } = [];
    /// <summary>Catalog-backed selectors, separate from ontology tastes.</summary>
    public AgentMealRequest[] MealRequests { get; init; } = [];
    /// <summary>Reevaluate existing meals by default; future requires explicit user intent.</summary>
    public string PreferenceApplication { get; init; } = "replan";
    /// <summary>Declared coverage; empty preserves legacy or explicitly partial plans.</summary>
    public string[] MealSlots { get; init; } = [];
    /// <summary>Backend-owned snapshot initialized lazily, preserving legacy proposals until reranking.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentSessionPreferences? Preferences { get; init; }
    public string? PendingQuestion { get; init; }
    public short? FocusDay { get; init; }
    public string? FocusMeal { get; init; }
    /// <summary>Backend-owned names the user already replaced or removed in this trip, so repeated "món khác" never cycles back to them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? ReplacedDishNames { get; init; }
    /// <summary>Backend-owned meals the user removed on purpose; they may stay empty although their meal slot is declared.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentScope[]? SkippedMeals { get; init; }
    /// <summary>
    /// Backend-owned: the skipped meals that were left empty only because no restaurant was close enough. A later ranking that arranges a close dish for
    /// one opens it again; a meal the user removed is never in here.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentScope[]? DistanceSkippedMeals { get; init; }
    /// <summary>Backend-owned places from the user's itinerary; a day without one uses the area of the whole trip.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentDayArea[]? DayAreas { get; init; }
    /// <summary>No longer written, since the model asks which days move; it stays so conversations already stored can still be read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentPlaceMatch? PendingDayArea { get; init; }
    /// <summary>Backend-owned label of a whole-trip area the user named; it tells that area apart from an origin picked on the map or by GPS.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NamedAreaLabel { get; init; }
    /// <summary>
    /// Backend-owned circles of a whole-trip zone read as several places ("nội đô"); the first equals the origin and radius. It counts only while it
    /// still matches the origin, so a point picked on the map or by GPS later replaces it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentZoneCircle[]? OriginZone { get; init; }
    /// <summary>Backend-owned wards of a whole-trip place named as a ward ("Hoàn Kiếm"): only restaurants in them count as inside the trip's area.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? OriginWards { get; init; }
    /// <summary>Backend-owned meals with no dish inside their named place, searched further out; only these meals may use the wider radius.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentWidenedMeal[]? WidenedMeals { get; init; }
    /// <summary>Backend-staged constraints awaiting explicit consent in a subsequent chat turn.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentState? PendingStateChange { get; init; }
    /// <summary>Backend-owned request retained while taste questions are unresolved; not yet confirmed trip state.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentPendingPlanningRequest? PendingPlanningRequest { get; init; }
    /// <summary>Backend-owned save question awaiting a reply; it never blocks the proposal and clients or the model cannot set it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentPendingSave? PendingSave { get; init; }
    /// <summary>Backend-owned mark that the last reply suggested a dish; it lives one turn so "ok" is read against that offer, and clients or the model cannot set it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? DishOffered { get; init; }
    /// <summary>Backend-owned: the dishes the last suggestion showed, so "thêm món đó" or "3 món này" can be added later; replaced by the next suggestion.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentOfferedDish[]? OfferedDishes { get; init; }
    /// <summary>
    /// Backend-owned: the conditions of the latest dish suggestion while it is still what the chat is about, so a price or budget
    /// answered after it suggests again instead of planning. Cleared when planning, a place or a catalog lookup starts; replaced by the next suggestion.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentLastSuggestion? LastSuggestion { get; init; }
    /// <summary>
    /// Backend-owned: what the user wants from the whole plan beyond the filters ("món đặc trưng Hà Nội", "món độc lạ"), set from get_recommendation's wish
    /// and kept for later replans of this trip until a call clears it with an empty wish. Each meal's dishes are picked for it before the taste ranking.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlanWish { get; init; }
    /// <summary>
    /// The price wish of the plan ("high" or "low") that the last get_recommendation used; a later ranking that sends none keeps it while the budget stays,
    /// and "none" or a new budget drops it, so "lập lịch đi" right after "3 củ, tiêu xả láng" still plans the dear dishes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlanPriceTier { get; init; }
    /// <summary>
    /// The order of the plan that the last get_recommendation used ("likes" for what the ANGI community likes most). A later ranking that sends none keeps it,
    /// so changing one day does not turn a community plan into a personalized one; a new plan drops it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlanSortBy { get; init; }
    /// <summary>
    /// Backend-owned: the latest suggestion lists (at most <see cref="AgentOfferedList.MaxKept"/>), each with the conditions that made it, so "dựa vào các món
    /// like nhiều nhất" can mean an earlier list than the last one. OfferedDishes stays the latest list.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentOfferedList[]? OfferedLists { get; init; }
    /// <summary>Backend-owned: restaurant names the user was asked to pick a branch for; only these may resolve to a branch whose name is longer.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? CatalogChoices { get; init; }
    /// <summary>Backend-owned: the total of the latest draft when it cost more than the budget, i.e. the budget the reply offered; a "có" may set exactly this amount.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? BudgetOffer { get; init; }
    /// <summary>Backend-owned stage of the questions asked before a new plan ("details", "preferences"); clients and the model cannot set it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlanningIntake { get; init; }
    /// <summary>Last observed exact UTC roadmap timestamp; unchanged timestamps preserve chat planning constraints.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? SourceRoadmapUpdatedAt { get; init; }
    /// <summary>First transcript sequence eligible for context after a fresh planning reset.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? HistoryStartSequence { get; init; }
    /// <summary>First transcript sequence shown to the user; set only when an expired conversation is reopened, so a reset hides old messages from the model but not from the chat.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? TranscriptStartSequence { get; init; }
}

/// <summary>A meal left empty because no dish was close enough (say there is none rather than send the user 20 km for one meal).</summary>
/// <param name="NearestKm">How far the nearest dish is: from the named place (<see cref="FromPlace"/>) or from the day's nearest other meal (<see cref="FromMeals"/>); null when none was found at all.</param>
/// <param name="Place">The place named for the day, for the reply.</param>
public sealed record AgentFarMeal(short DayNumber, string MealSlot, double? NearestKm, string? Place, string Reason)
{
    public const string FromPlace = "place";
    public const string FromMeals = "meals";
    /// <summary>No dish within <c>AgentDayClustering.HardLegKm</c> of the area the trip's other days stay in (a trip without an itinerary); NearestKm is from that area.</summary>
    public const string FromTrip = "trip";
}

/// <summary>Where the traveler is on one day; that day's dishes are searched within the radius around this point.</summary>
/// <param name="District">The district around that point, shown to the user so a wrongly located place is noticed before any dish is chosen.</param>
/// <param name="Zone">For a zone read as several places: every circle of the day's area, the first one equal to this point and radius; null for one place.</param>
/// <param name="Wards">For a place named as a ward: the wards its restaurants must be in, so the day never takes in the wards around it; null otherwise.</param>
public sealed record AgentDayArea(short DayNumber, string Label, decimal Latitude, decimal Longitude, decimal RadiusKm, string? District = null, AgentZoneCircle[]? Zone = null,
    string[]? Wards = null)
{
    /// <summary>Equal when every field, every ward and every zone circle match, so a day read back from storage equals the day it was saved from.</summary>
    public bool Equals(AgentDayArea? other) => other is not null && DayNumber == other.DayNumber && Label == other.Label && Latitude == other.Latitude &&
        Longitude == other.Longitude && RadiusKm == other.RadiusKm && District == other.District && (Wards ?? []).SequenceEqual(other.Wards ?? []) &&
        (Zone ?? []).SequenceEqual(other.Zone ?? []);

    public override int GetHashCode() => HashCode.Combine(DayNumber, Label, Latitude, Longitude, RadiusKm, District, Zone?.Length ?? 0);
}

/// <summary>One located place of a zone: a circle the zone's dishes may fall in, bound to its wards when the place is a ward.</summary>
public sealed record AgentZoneCircle(string Label, decimal Latitude, decimal Longitude, decimal RadiusKm, string[]? Wards = null)
{
    /// <summary>Equal when every field and every ward match, so a circle read back from storage equals the circle it was saved from.</summary>
    public bool Equals(AgentZoneCircle? other) => other is not null && Label == other.Label && Latitude == other.Latitude && Longitude == other.Longitude &&
        RadiusKm == other.RadiusKm && (Wards ?? []).SequenceEqual(other.Wards ?? []);

    public override int GetHashCode() => HashCode.Combine(Label, Latitude, Longitude, RadiusKm, Wards?.Length ?? 0);
}

/// <summary>One meal whose search reached this radius around its named place, because nearer restaurants have nothing for it.</summary>
public sealed record AgentWidenedMeal(short DayNumber, string MealSlot, decimal RadiusKm);

/// <summary>Bounded user messages collected across clarification turns. The figures are no longer filled; they stay so conversations already stored can still be read.</summary>
public sealed record AgentPendingPlanningRequest(string[] Messages, short? NumDays = null,
    decimal? TotalBudget = null, decimal? DailyBudget = null);

/// <summary>The exact proposal version a save question is about, so a later "ok" can never save a different plan.</summary>
public sealed record AgentPendingSave(long ProposalId, int ProposalVersion, string Stage);

/// <summary>One backend-priced itinerary item with stable proposal identity.</summary>
public sealed record AgentItem(string ItemKey, long? SourceItemId, short DayNumber, string MealSlot,
    short SortOrder, int DishId, Guid? RequestId = null, decimal Price = 0, string? DishName = null,
    string? RestaurantName = null, decimal? Latitude = null, decimal? Longitude = null,
    string? RankingFingerprint = null);

/// <summary>Backend-issued candidate provenance restricted to a day and meal.</summary>
/// <param name="Basis">How these dishes were ranked: "personalized" (reco ranked them by the user's taste), "community" (most liked first,
/// sortBy='likes', and every plan with no taste to follow), "rating" (no taste ranking, only in older previews). Null in the oldest previews.</param>
/// <param name="Named">True when the user named this dish for this meal in an edit: the trip's area, price cap, tags, opening hours and budget do not
/// reject it, because the user asked for it.</param>
public sealed record AgentCandidateGrant(short? DayNumber, string? MealSlot, int[] DishIds, Guid? RequestId,
    AgentState Constraints, string? Basis = null, bool Named = false);

/// <summary>Full immutable itinerary and trusted provenance, independent of any saved roadmap.</summary>
public sealed record AgentSnapshot(AgentState State, AgentItem[] Items, AgentCandidateGrant[] Grants,
    long? BaseRoadmapId = null, DateTime? BaseRoadmapUpdatedAt = null, AgentChange[]? Changes = null, AgentScope? Scope = null,
    AgentItem[]? RetainedItems = null, AgentDishNote[]? DishNotes = null, AgentDaySummary[]? DaySummaries = null, string[]? Notes = null,
    short? BaseRoadmapNumDays = null, string? Basis = null);

/// <summary>Model-worded text about one dish in a preview; shown as the model wrote it. Never saved to the roadmap.</summary>
public sealed record AgentDishNote(int DishId, string? Intro, string? Reason);

/// <summary>Model-worded conclusion about one day of a preview, checked the same way.</summary>
public sealed record AgentDaySummary(short DayNumber, string Summary);

/// <summary>Explicit mutation scope; null day and meal mean the whole trip.</summary>
public sealed record AgentScope(short? DayNumber = null, string? MealSlot = null)
{
    /// <summary>Checks whether a proposed mutation belongs to this explicit scope.</summary>
    public bool Contains(AgentItem item) => (!DayNumber.HasValue || item.DayNumber == DayNumber) &&
        (MealSlot is null || item.MealSlot == MealSlot);

    /// <summary>A broad candidate search can authorize a narrower edit without widening its mutation boundary.</summary>
    public bool Covers(AgentScope other) => (!DayNumber.HasValue || DayNumber == other.DayNumber) &&
        (MealSlot is null || MealSlot == other.MealSlot);
}

/// <summary>Deterministic validation including route uncertainty and current total cost.</summary>
/// <param name="ScopeRejectedItemKeys">Set only when every error is a missing in-scope grant; internal repair input, never serialized.</param>
/// <param name="AvoidableRepeatItemKeys">New items repeating a dish name while an unused authorized dish fits that position; never blocking or serialized.</param>
public sealed record AgentValidation(string[] Errors, string[] Warnings, decimal TotalCost, AgentDayRoute[] Routes,
    [property: JsonIgnore] string[]? ScopeRejectedItemKeys = null,
    [property: JsonIgnore] string[]? AvoidableRepeatItemKeys = null);

/// <summary>Internal context loaded only after ownership checks.</summary>
public sealed class AgentContext
{
    public required long ConversationId { get; init; }
    public required int UserId { get; init; }
    public long? TurnId { get; set; }
    public long? AttemptId { get; set; }
    public required AgentState State { get; set; }
    public AgentSnapshot? Source { get; set; }
    public int? ProposalVersion { get; set; }
    public DTOs.Agent.AgentProposalDto? CurrentProposal { get; init; }
    public List<AgentScope> AlternativeScopes { get; } = [];
    public Domain.Entities.Roadmap? Roadmap { get; init; }
    /// <summary>Set when the roadmap this conversation was attached to has since been deleted; the model is told so and the turn goes on without it.</summary>
    public bool AttachedRoadmapDeleted { get; init; }
    /// <summary>Set when the ready draft was built on a roadmap revision that has since been edited or deleted; it was left out and is discarded at the end of the turn.</summary>
    public bool OutdatedProposalDropped { get; init; }
    /// <summary>Meals outside the model's editMeals that its output changed and the backend put back from the source this turn.</summary>
    public AgentScope[] RestoredMeals { get; set; } = [];
    public required DTOs.Agent.SendAgentMessageRequestDto Request { get; init; }
    public List<AgentTranscript> History { get; init; } = [];
    /// <summary>Oldest history messages left out of the prompt when the turn would exceed the context limit; History itself stays whole for evidence checks.</summary>
    public int PromptHistorySkip { get; set; }
    /// <summary>The history the model reads this turn.</summary>
    public IEnumerable<AgentTranscript> PromptHistory => History.Skip(PromptHistorySkip);
    public List<AgentCandidateGrant> Grants { get; } = [];
    /// <summary>The rest of each ranked list, never sent to the model; only the backend uses it to replace an avoidable repeat.</summary>
    public List<AgentCandidateGrant> ReserveGrants { get; } = [];
    public List<AgentToolExchange> Exchanges { get; } = [];
    /// <summary>The model's wording for the preview this turn produced, attached to the final dishes.</summary>
    public AgentOutput? PreviewOutput { get; set; }
    /// <summary>Latest backend-observed availability per requested day/meal in this turn.</summary>
    public List<AgentMealCoverage> MealCoverage { get; } = [];
    public string? RepairFeedback { get; set; }
    /// <summary>Valid JSON proposal rejected by business validation, retained for a bounded model correction.</summary>
    public AgentOutput? RejectedOutput { get; set; }
    public bool ReplanAfterConfirmation { get; set; }
    public AgentState? ConstraintBaseline { get; set; }
    /// <summary>Dish/restaurant requests the backend placed on one meal this turn; a later model state cannot widen or drop them.</summary>
    public List<AgentMealRequest> PlacedRequests { get; } = [];
    /// <summary>The dish requests the state held when the turn began; only these can be dropped as already placed (AgentScopedPlanning.FreshMealRequests).</summary>
    public AgentMealRequest[] TurnStartMealRequests { get; set; } = [];
    /// <summary>Older dish requests a ranking dropped this turn, so the final state the model writes cannot bring them back.</summary>
    public List<AgentMealRequest> DroppedMealRequests { get; } = [];
    /// <summary>A dish name suggest_dish found nowhere on ANGI this turn, with its province; the turn then searches the web for it.</summary>
    public (string Dish, string? Province)? MissingDish { get; set; }
    /// <summary>Days of this turn's plan whose own place has no ANGI restaurant, with how far the day's meals are from it; the turn adds what the web knows there.</summary>
    public Dictionary<short, (string Label, double FarthestKm)> EmptyPlaces { get; } = [];
    public object[] CatalogTags { get; set; } = [];
    /// <summary>Catalog tag names by ID, used to check that a tag the model adds is grounded in the user's wording.</summary>
    public IReadOnlyDictionary<short, string> CatalogTagNames { get; set; } = new Dictionary<short, string>();
    /// <summary>Trusted tool failures/coverage hints used to construct the user-visible reply.</summary>
    public string? ToolNotice { get; set; }
    /// <summary>The last unmatched catalog lookup of the turn (name not found, near matches); kept when later rankings reset ToolNotice.</summary>
    public string? CatalogNotice { get; set; }
    /// <summary>The last exact catalog match of the turn; answers a direct catalog question but is never a clarification reply.</summary>
    public string? CatalogAnswer { get; set; }
    /// <summary>Set after a repeated identical tool request; the next provider call must return a final output.</summary>
    public bool ToolsClosed { get; set; }
    /// <summary>
    /// A draft the backend already holds (a plan from its own arrangement) while one more model call writes only the reply for it; null otherwise.
    /// </summary>
    public AgentOutput? DraftToWord { get; set; }
    /// <summary>What the backend already did this turn, told to the model in the call that only writes the reply (the draft or the edit is fixed).</summary>
    public string? WordingNote { get; set; }
    /// <summary>Set when a recommendation was requested before the province and duration were known; the model asks for them.</summary>
    public bool TripDetailsMissing { get; set; }
    /// <summary>Set when the preferences question was asked before this message; once the model reads an answer in it, this turn plans.</summary>
    public bool IntakeComplete { get; set; }
    /// <summary>Provinces ANGI has restaurants in, loaded only while no plan exists; a province outside it never enters the trip.</summary>
    public IReadOnlyCollection<string>? CatalogProvinces { get; set; }
    /// <summary>A province the model read that ANGI has no data for; the turn says so and asks again.</summary>
    public string? UnknownPlace { get; set; }
    /// <summary>Restaurant names whose lookup this turn found several branches; they become state.CatalogChoices when the turn ends.</summary>
    public HashSet<string> AmbiguousNames { get; } = [];
    /// <summary>Set when the previous reply suggested a dish, so a short answer is read against that offer instead of as a bare acknowledgement.</summary>
    public bool DishOffered { get; set; }
    /// <summary>The conditions of this turn's dish suggestion; they become state.LastSuggestion when the turn ends.</summary>
    public AgentLastSuggestion? Suggested { get; set; }
    /// <summary>Per meal, the prices a priceTier ranking kept and the meal's cheapest and dearest dish on ANGI; empty without a priceTier.</summary>
    public Dictionary<string, AgentPriceTierRange> PriceTiers { get; } = [];
    /// <summary>Days this message moved to another place on an existing plan; they need new dishes.</summary>
    public short[] MovedDays { get; set; } = [];
    /// <summary>locate_places ran in this turn, so the places the trip holds are the ones the user just named.</summary>
    public bool LocatedThisTurn { get; set; }
    /// <summary>A new plan in this turn dropped the places of the earlier plan.</summary>
    public bool PlacesDropped { get; set; }
    /// <summary>A get_recommendation in this turn made a whole new plan (newPlan on the full trip): the earlier plan's dishes are not "replaced" dishes.</summary>
    public bool NewWholePlan { get; set; }
    /// <summary>A plan from the shown list found fewer listed dishes (Listed) than meals to fill (Meals): each listed dish goes first, the rest come from the catalog.</summary>
    public (int Listed, int Meals)? OfferedTooFew { get; set; }
    public bool ItineraryChanged => MovedDays.Length > 0;
    /// <summary>
    /// True when ANGI has no restaurant around the point the user pinned on the map. A fact for the model to tell; the backend writes no place sentence of its own
    /// (its old place note was no longer shown since PR #123 while the prompt still told the model not to repeat it).
    /// </summary>
    public bool PinnedAreaEmpty { get; set; }
    /// <summary>The zone a suggestion of this turn was asked around, with what was located; returned to the model to word.</summary>
    public AgentZoneReport? SuggestionZone { get; set; }
    /// <summary>How far, in km, a suggestion around a named place searched; null when no place was named.</summary>
    public decimal? SuggestionSearchedKm { get; set; }
    /// <summary>Set when nothing fitted within the named place's own radius and the suggestion found dishes further out, at this many km.</summary>
    public decimal? SuggestionWidenedKm { get; set; }
    /// <summary>The lowest price among every dish the last suggest_dish search matched (before the taste ranking picked the shown ones); null when none matched.</summary>
    public decimal? SuggestionCheapest { get; set; }
    /// <summary>A suggestion by meal with mealsBudget: each meal's price cap, in the order of its meals; null otherwise.</summary>
    public decimal?[]? SuggestionMealCaps { get; set; }
    /// <summary>
    /// The changes edit_plan resolved in this turn (additions next to what meals have, replacements of named dishes, removals). The turn's draft is these
    /// changes, whatever shape the model's output takes: the model only words the reply.
    /// </summary>
    public List<AgentChange>? PreparedChanges { get; set; }
    /// <summary>True when the suggestion was asked in a province or city the model read as one and ANGI has no restaurant there.</summary>
    public bool SuggestionNoDataProvince { get; set; }
    /// <summary>
    /// The catalog province of the place a suggestion was located around. A trip with no province yet takes it, so "lập lịch 3 ngày" after searching
    /// "nội thành Hà Nội" is planned in Hà Nội instead of asking the province three times.
    /// </summary>
    public string? SuggestionProvince { get; set; }
    /// <summary>True when the suggestion's area is a whole province (areaKind province), so the trip's own area does not narrow it.</summary>
    public bool SuggestionWholeProvince { get; set; }
    /// <summary>True once this turn told the model that a whole-trip ranking with a side kind (drinks, desserts) makes every meal that kind.</summary>
    public bool SideKindPlanChecked { get; set; }
    /// <summary>True while an edit searches for a dish the user named: the trip's area, price cap, opening hours and repeat rule do not filter it out.</summary>
    public bool NamedEditUnbounded { get; set; }
    /// <summary>
    /// When a suggestion found nothing inside the trip's own area: that area ("1 km quanh Đống Đa") and how many matching dishes the whole province has,
    /// so the reply says where it looked instead of "the province has none".
    /// </summary>
    public string? SuggestionTripArea { get; set; }
    /// <summary>The matching dishes in the whole province when nothing was found inside the trip's own area; null otherwise.</summary>
    public int? SuggestionProvinceCount { get; set; }
    /// <summary>What suggest_dish found; the turn ends once the model has worded it, because no plan is involved.</summary>
    public AgentDishSuggestion? DishSuggestion { get; set; }
    /// <summary>A long plan cut to the days this message names, sent to the model instead of Source; null sends Source whole.</summary>
    public AgentSnapshot? PromptSource { get; set; }
    /// <summary>The question the backend is waiting on, for the model to read this message against; null when nothing waits.</summary>
    public string? AwaitedAnswer { get; set; }
    /// <summary>What this provider call may do; the orchestrator moves it through the turn.</summary>
    public AgentTurnPhase Phase { get; set; } = AgentTurnPhase.Act;
    /// <summary>The tool named in the read step, for the forced call.</summary>
    public string? ForcedTool { get; set; }
    /// <summary>
    /// The state the read step gave for this message, shown to the forced call so it fills the tool from that reading instead of reading again;
    /// without it the forced call cannot see what the read step put in mealRequests.
    /// </summary>
    public AgentState? ReadState { get; set; }
    /// <summary>The province and duration the read step heard this turn, kept after ReadState is cleared so a later trip question can still be dropped.</summary>
    public (string? Province, short? NumDays) ReadTrip { get; set; }
    /// <summary>The place the read step heard this message name (AgentOutput.Place) for the tool it asked for; null when it named none.</summary>
    public string? ReadPlace { get; set; }
    /// <summary>
    /// The days and meals the read step said this message is about (its scope and editMeals); empty for the whole trip. The backend narrows a long plan's
    /// prompt and decides whether it assembles the whole trip from this reading, never from the message's words.
    /// </summary>
    public AgentScope[] ReadScopes { get; set; } = [];
    /// <summary>A tool call that left out ReadPlace was sent back once this turn; the next call is taken as it is.</summary>
    public bool ReadPlaceChecked { get; set; }
    /// <summary>True once a place that was not found, sent with no parts beyond its own name, went back to the model this turn for its address (AgentToolExecutor.PlaceNeedsParts).</summary>
    public bool PartsAsked { get; set; }
    /// <summary>The dish name suggest_dish found no dish for this turn and answered with nearNames; the names chosen from them must be that dish.</summary>
    public string? NearAsked { get; set; }
    /// <summary>Meals of this turn's rankings that the suggested dishes could not fill, filled from the whole catalog instead; told to the model as a warning.</summary>
    public List<string> OfferedShortfall { get; } = [];
    /// <summary>Null when this turn's ranking had no plan wish; true when every meal's pick step ran; false when one failed and that meal was ranked without it.</summary>
    public bool? PlanWishApplied { get; set; }
    /// <summary>Meals whose dishes fitting the plan wish were fewer than their days, so the rest of their days use the ordinary taste ranking.</summary>
    public List<string> WishShortMeals { get; } = [];
    /// <summary>The longest straight-line leg of each day the backend arranged this turn (suggestedDays); a draft leg longer than both this and 10 km goes back to the model once (AgentOrchestrator.LongLegs).</summary>
    public Dictionary<short, double> ClusteredMaxLegKm { get; } = [];
    /// <summary>Where each dish of this turn's suggestedDays is, by day: a single-meal fetch later in the turn, before any draft exists, keeps its dishes near them.</summary>
    public Dictionary<short, List<(string MealSlot, double Latitude, double Longitude)>> ArrangedPoints { get; } = [];
    /// <summary>
    /// The dish the backend arranged for each day and meal this turn (suggestedDays), latest arrangement of a day winning. A create_proposal keeps these
    /// dishes on those meals, so the model cannot copy one day's dishes into another day that was arranged with different ones.
    /// </summary>
    public Dictionary<(short DayNumber, string MealSlot), int> ArrangedPicks { get; } = [];
    /// <summary>
    /// The normalized dish name of each <see cref="ArrangedPicks"/> entry. A later fetch of one day in the same turn treats the other days' names as used,
    /// so it does not repeat the dishes just arranged for those days.
    /// </summary>
    public Dictionary<(short DayNumber, string MealSlot), string> ArrangedNames { get; } = [];
    /// <summary>Meals this turn left empty because no dish was close enough: none inside the place named for the day, or none within 10 km of the day's other meals.</summary>
    public List<AgentFarMeal> FarMeals { get; } = [];
    /// <summary>Provinces without ANGI data that were the only places located this turn: no plan is drafted in this turn (AgentOrchestrator).</summary>
    public List<string> NoDataPlaces { get; } = [];
    /// <summary>
    /// Why no plan may be made or changed this turn (a place that could not be found, a start date already past), as the instruction the model gets:
    /// get_recommendation and edit_plan refuse, and a draft goes back once, then is dropped (AgentOrchestrator). Null when planning is allowed.
    /// </summary>
    public string? PlanRefusal { get; set; }
    /// <summary>How far the first meal of each day the backend arranged this turn is from the place named for that day; a draft starting beyond 12 km and more than 1 km farther than this goes back once (AgentOrchestrator.FarStarts).</summary>
    public Dictionary<short, double> ClusteredStartKm { get; } = [];
    /// <summary>
    /// Starts this turn's web search for the given words and, for a schedule, the days asked (the search keeps no day past them); null when the web search
    /// is not available. Set by the use case, called at most once.
    /// </summary>
    public Func<string, short?, Task<AgentWebResult>>? WebStarter { get; set; }
    /// <summary>The composer's web switch is on: the read step still runs, so the model writes the web query with the conversation's context.</summary>
    public bool WebSwitch { get; set; }
    /// <summary>Whether the user still has a web search today; null when unknown (taken as yes). Set by the use case.</summary>
    public Func<bool>? WebLeft { get; set; }
    /// <summary>The province without ANGI data this turn searched the web for: the turn answers with the web places alone.</summary>
    public string? NoDataWeb { get; set; }
    /// <summary>The opening of that web reply when the place has some ANGI data but too little for the plan; null for a place with none.</summary>
    public string? NoDataWebOpening { get; set; }
    /// <summary>The web search running beside this turn (asked by the composer's web switch or by the read step's webSearch flag).</summary>
    public Task<AgentWebResult>? WebTask { get; set; }

    /// <summary>Starts the web search once for the given words, sent as they are, and the schedule's days when known; later calls keep the running one.</summary>
    public void StartWeb(string query, short? days = null)
    {
        if (WebTask is null && WebStarter is { } start) WebTask = start(query, days);
    }
    /// <summary>
    /// The first accepted get_recommendation call of this turn: later calls of the same turn keep its fromOffered, offered lists and wish, so the model
    /// cannot switch a plan to earlier suggestions after the user's message was read as a plain plan.
    /// </summary>
    public AgentPlanChoice? FirstRecommendation { get; set; }
}

/// <summary>Scoped evidence from actual recommendation results, never a model's claim of missing dishes.</summary>
public sealed record AgentMealCoverage(short DayNumber, string MealSlot, int AvailableCount,
    string Fingerprint, string[] RequiredTags);

/// <summary>One dish suggest_dish picked, with the only facts a reply may state about it.</summary>
/// <param name="Meals">The meals the dish fits, in words; null when it fits any meal or the user already named one.</param>
/// <param name="Basis">Why the dish is shown: personalized (the user's taste ranking), community (likes and ratings) or ai_knowledge (a dish the model named
/// from common knowledge that the catalog holds); set by the backend, never by the model.</param>
/// <param name="Note">For an ai_knowledge dish, the model's one-line reason.</param>
/// <param name="Hours">The restaurant's weekly opening hours in short form ('T2–CN 07:00–22:00'), or a note that it has not listed them.</param>
/// <param name="Specialty">For a specialty suggestion: the specialty this dish is found for ("Phở"), shown before it.</param>
/// <param name="Marks">For a specialty suggestion: what backs the dish, in words (likes, the restaurant's rating, a fit with the user's taste); null for none.</param>
public sealed record AgentSuggestedDish(string Name, string Restaurant, decimal Price, string? Address, string? Meals = null, int DishId = 0, long RestaurantId = 0,
    string? Basis = null, string? Note = null, string? Hours = null, string? Specialty = null, string? Marks = null);

/// <summary>A dish the model named from common knowledge for a broad suggestion: its name and a one-line reason. OnAngi marks a name the catalog holds that
/// the list above already shows. Aliases are other usual spellings the model gives ("Cafe trứng" for "Cà phê trứng"), used only for the catalog lookup.</summary>
public sealed record AgentAiDish(string Name, string Reason, bool OnAngi = false, string[]? Aliases = null);

/// <summary>The three bases a suggestion can show, in display order.</summary>
public static class AgentSuggestionBasis
{
    public const string Personalized = "personalized";
    public const string Community = "community";
    /// <summary>On ANGI and fitting the request, with neither a taste ranking nor community likes or reviews behind it.</summary>
    public const string Catalog = "catalog";
    public const string AiKnowledge = "ai_knowledge";
}

/// <summary>
/// How a preview's dishes were chosen, shown with the plan: by the user's taste, or by community likes when there is no taste to follow.
/// A preview whose meals came from different bases is "mixed"; dishes the user named themselves carry no basis.
/// </summary>
public static class AgentPlanBasis
{
    public const string Personalized = "personalized";
    public const string Community = "community";
    public const string Rating = "rating";
    public const string Mixed = "mixed";

    /// <summary>The preview's basis from the grants of its dishes: the single basis they share, "mixed" when they differ, null when none is known.</summary>
    public static string? Of(IEnumerable<AgentItem> items, IReadOnlyList<AgentCandidateGrant> grants)
    {
        var bases = items.Select(item => grants.LastOrDefault(grant => grant.DishIds.Contains(item.DishId) &&
                (!grant.DayNumber.HasValue || grant.DayNumber == item.DayNumber) && (grant.MealSlot is null || grant.MealSlot == item.MealSlot))?.Basis)
            .Where(basis => basis is not null).Distinct().ToArray();
        return bases.Length switch { 0 => null, 1 => bases[0], _ => Mixed };
    }
}

/// <summary>
/// The suggest_dish conditions of the latest suggestion; BudgetShare means the price cap is the trip budget shared over every meal, worked out again from the current budget,
/// Now means the user wants to eat right now, so the backend reads the time again on every refinement, and DishNames are the exact catalog names the model
/// chose from near names, kept so "rẻ hơn" still searches the dish ANGI calls by that name. MealSlots are the meals of a one-day suggestion, with Count dishes each.
/// </summary>
public sealed record AgentLastSuggestion(string? MealSlot = null, short[]? TagIds = null, short[]? ExcludeTagIds = null, decimal? MinPrice = null, decimal? MaxPrice = null,
    int Count = 10, string? NameQuery = null, string? DishForm = null, string? Area = null, bool BudgetShare = false, string? SortBy = null, bool Now = false,
    string[]? DishNames = null, string[]? MealSlots = null, string? AreaKind = null, string[]? AreaParts = null, string? Wish = null, bool Mixed = false)
{
    /// <summary>The province the suggestion searched, as the user named it; a plan asked right after it without a province plans there.</summary>
    public string? Province { get; init; }
}

/// <summary>One suggestion list the chat showed: its id, the conditions that made it and its dishes.</summary>
/// <param name="AiOnly">Dishes the model named from common knowledge that ANGI does not hold: shown for reference, never planned.</param>
public sealed record AgentOfferedList(int Id, AgentLastSuggestion? Conditions, AgentOfferedDish[] Dishes, AgentAiDish[]? AiOnly = null)
{
    /// <summary>How many suggestion lists the state keeps.</summary>
    public const int MaxKept = 5;
}

/// <summary>One meal's priceTier share: the kept dishes cost From..To, and the meal's dishes on ANGI range from Lowest to Highest.</summary>
public sealed record AgentPriceTierRange(decimal From, decimal To, decimal Lowest, decimal Highest, int Kept);

/// <summary>A dish a suggestion showed: enough for the model to put it on a day and meal later without searching again.</summary>
/// <param name="Hours">The restaurant's weekly opening hours in short form, so a later question about when it opens is answered from data.</param>
public sealed record AgentOfferedDish(int DishId, string Name, long RestaurantId, string Restaurant, string? Basis = null, string? Hours = null);

/// <summary>The dishes picked for a suggestion, whether they were really ranked by the user's taste, and the fixed reply shown for a suggestion by meal or when the model wrote no reply.</summary>
/// <param name="Area">The place the user named that the search stayed around.</param>
/// <param name="AreaNotFound">The place the user named that could not be located, so the search was not narrowed to it.</param>
/// <param name="PriceBelow">When nothing fits the asked price: the nearest catalog price under it for the same search, else null.</param>
/// <param name="PriceAbove">When nothing fits the asked price: the nearest catalog price over it for the same search, else null.</param>
/// <param name="ByMeal">The dishes of several meals, listed grouped by meal (see MealGroups). The model words the reply around that list, so it can answer
/// a question about them ("100k có ăn được cả sáng và tối không"); the fixed reply is only the fallback when the model wrote none.</param>
/// <param name="WishApplied">Null when no wish was asked; true when the dishes were picked for the wish; false when the pick step failed and the list
/// was ranked without it, so the reply must not claim they match the wish.</param>
public sealed record AgentDishSuggestion(AgentSuggestedDish[] Dishes, bool Personalized, bool AroundPin, string FixedReply, bool HasPlan = false, string? Area = null, string? AreaNotFound = null,
    decimal? PriceBelow = null, decimal? PriceAbove = null, bool ByMeal = false, bool? WishApplied = null)
{
    /// <summary>A broad suggestion shown in groups by basis (personalized, community, then the model's ai_knowledge dishes).</summary>
    public bool Mixed { get; init; }
    /// <summary>The per-meal share of the trip budget the search used (the result's perMealCap); null when the price cap was not the trip budget.</summary>
    public decimal? PerMealCap { get; init; }
    /// <summary>The model may add up to five dishes from common knowledge: a mixed suggestion for a province or around a place the user named.</summary>
    public bool AiWanted { get; init; }
    /// <summary>The price bounds the user asked for: the AI group keeps only catalog dishes within them, and its names not on ANGI say their price is not checked.</summary>
    public decimal? AiMinPrice { get; init; }
    /// <inheritdoc cref="AiMinPrice"/>
    public decimal? AiMaxPrice { get; init; }
    /// <summary>
    /// The user has no taste profile yet, so the empty taste group is explained by a note. When the user has one but reco could not rank (an error), the group
    /// is only left out, so a user with a profile is never told they have none.
    /// </summary>
    public bool NoTasteProfile { get; init; }
    /// <summary>The place the user named for this suggestion; the model's dishes are taken from the catalog only inside it. Null for a whole province.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ANGI.Application.Common.Models.Discovery.NearbyArea? AiArea { get; init; }
    /// <summary>The province the suggestion searched, where the model's dish names are looked up.</summary>
    public string? Province { get; init; }
    /// <summary>The model's dishes the catalog does not hold, or already shows above (OnAngi).</summary>
    public AgentAiDish[] AiOnly { get; init; } = [];
    /// <summary>The community group holds only dishes the ranking found for a taste stated in this message, most liked first.</summary>
    public bool CommunityByTaste { get; init; }
    /// <summary>The dishes are the specialties the model named, found on ANGI; the groups are labelled as specialties.</summary>
    public bool Specialty { get; init; }
    /// <summary>A suggestion by meal: each meal asked and how many of Dishes, in order, belong to it (0 when the meal found none).</summary>
    public AgentMealGroup[]? MealGroups { get; init; }
}

/// <summary>
/// One meal of a suggestion by meal: its slot, how many dishes of the suggestion, in order, are for it, and the cheapest dish price the search found for
/// that meal under the same conditions (shown or not), when known.
/// </summary>
public sealed record AgentMealGroup(string Meal, int Count, decimal? Cheapest = null);

/// <summary>What the first ranking call of a turn chose about earlier suggestions and the plan wish.</summary>
public sealed record AgentPlanChoice(bool FromOffered, int[]? OfferedListIds, AgentScope[]? OfferedMeals, string? Wish);

/// <summary>Completed user and assistant text suitable for a bounded context window.</summary>
public sealed record AgentTranscript(string Role, string Content);

/// <summary>One allowlisted provider tool call with opaque provider correlation ID.</summary>
public sealed record AgentToolCall(string Id, string Name, JsonElement Arguments)
{
    /// <summary>Opaque provider correlation metadata, retained only within the current tool round-trip.</summary>
    [JsonIgnore]
    public JsonElement? ProviderExtraContent { get; init; }
}

/// <summary>In-memory tool round preserving provider call/result associations.</summary>
public sealed record AgentToolExchange(AgentToolCall[] Calls, JsonElement[] Results);

/// <summary>Provider-neutral LLM step, containing either tool requests or one structured result.</summary>
public sealed record AgentLlmStep(AgentToolCall[] Tools, AgentOutput? Output, int? Tokens = null, AgentLlmFailure? Failure = null)
{
    /// <summary>Input tokens the provider read from its prompt cache, billed at a fraction of the normal rate; null when the provider did not report it.</summary>
    public int? CachedTokens { get; init; }

    /// <summary>The model's raw text when it could not be read as the output schema; only for the local Development trace.</summary>
    [JsonIgnore]
    public string? RawContent { get; init; }

    /// <summary>Creates a failed step that cannot be mistaken for malformed model output requiring repair.</summary>
    public static AgentLlmStep Failed(AgentLlmFailureKind kind, int? httpStatus = null, int? retryAfterSeconds = null, int? tokens = null) =>
        new([], null, tokens, new(kind, httpStatus, retryAfterSeconds));
}

/// <summary>Allowlisted output returned by the LLM; prices and provenance are never accepted here.</summary>
public sealed record AgentOutput
{
    public required string Action { get; init; }
    public required string Reply { get; init; }
    /// <summary>The read step's reading that the user explicitly asked to search the web; the backend runs one bounded web search beside the turn.</summary>
    public bool? WebSearch { get; init; }
    /// <summary>With webSearch: what to search the web for, written by the model with what the conversation makes clear; the backend sends it as is.</summary>
    public string? WebQuery { get; init; }
    /// <summary>Dish named in a general food question refused as out of scope; offered only if the user's own message names it.</summary>
    public string? SuggestedDish { get; init; }
    /// <summary>Allowlisted question intent; free provider text is never a factual response.</summary>
    public string? Clarification { get; init; }
    public AgentState? State { get; init; }
    public bool ConstraintsChangeConfirmed { get; init; }
    public int? BaseProposalVersion { get; init; }
    public AgentScope Scope { get; init; } = new();
    /// <summary>The days and meals the model read as the ones to change when editing an existing plan; the backend keeps every other meal from the source.</summary>
    public AgentScope[]? EditMeals { get; init; } = [];
    public AgentItem[] Items { get; init; } = [];
    public AgentChange[] Changes { get; init; } = [];
    public AgentDishNote[]? DishNotes { get; init; } = [];
    public AgentDaySummary[]? DaySummaries { get; init; } = [];
    /// <summary>The model's reading of a reply to the question the backend is waiting on; it grants nothing until AgentConfirmationPolicy has checked that question is open.</summary>
    public string? PendingAnswer { get; init; }
    /// <summary>The trip start the model read from a reply to the start date question, as yyyy-MM-dd; the backend still checks it.</summary>
    public string? AnswerStartDate { get; init; }
    /// <summary>The trip end when the reply named a range, as yyyy-MM-dd.</summary>
    public string? AnswerEndDate { get; init; }
    /// <summary>With action use_tool: the one tool the model asks for, because it has no tools while it reads a message.</summary>
    public string? Tool { get; init; }
    /// <summary>
    /// With action use_tool: the place this message itself names for the request (a province as its catalog entry, else a town, district, street or landmark
    /// as written), null when it names none. The trip state cannot hold a province ANGI has no data for, so without this field "Hưng Yên" was lost between the
    /// read step and the tool call and the tool ran on the earlier Hà Nội. The tool step must carry it; the backend checks that it did.
    /// </summary>
    public string? Place { get; init; }
    /// <summary>Only after a mixed suggest_dish result with aiDishesWanted: up to five dishes the province is known for, named from common knowledge.
    /// The backend looks each up in the catalog; any other output leaves it empty.</summary>
    public AgentAiDish[]? AiDishes { get; init; } = [];
}

/// <summary>What a provider call may do. A model holding tools tends to call one even when none fits, so it first reads the message with none.</summary>
public enum AgentTurnPhase
{
    /// <summary>All tools are offered: following up on data a tool returned, or repairing an output.</summary>
    Act,
    /// <summary>No tools: the model reads the message and answers it, or names the tool it needs.</summary>
    Read,
    /// <summary>Only the tool named in the read step, which the model must call.</summary>
    Forced
}

/// <summary>One bounded delta operation referencing a stable source item key.</summary>
public sealed record AgentChange(string Type, string? TargetItemKey, AgentItem? Item);

/// <summary>Serializes Agent data consistently and rejects unrecognized input fields.</summary>
public static class AgentJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>Writes a structured snapshot or response as camel-case JSON.</summary>
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Reads a persisted versioned payload, rejecting missing root values.</summary>
    public static T Read<T>(string value) => JsonSerializer.Deserialize<T>(value, Options)
        ?? throw new JsonException("Missing Agent payload.");

    /// <summary>Returns the documented snake-case representation of an enum.</summary>
    public static string Name<T>(T value) where T : struct, Enum => JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    /// <summary>Uses the same chronological order for stored previews, restored previews and route calculation.</summary>
    public static AgentItem[] OrderItems(IEnumerable<AgentItem> items) => items.OrderBy(item => item.DayNumber)
        .ThenBy(item => Array.IndexOf(UseCases.Validators.Agent.AgentStateValidator.Meals, item.MealSlot))
        .ThenBy(item => item.SortOrder).ThenBy(item => item.ItemKey, StringComparer.Ordinal).ToArray();

    /// <summary>Builds a proposal source from the current official aggregate while retaining item IDs.</summary>
    public static AgentSnapshot FromRoadmap(Domain.Entities.Roadmap roadmap, AgentState state) => new(state,
        roadmap.Days.SelectMany(day => day.Items.Select(item => new AgentItem(
            $"r{item.Id}", item.Id, day.DayNumber, Name(item.MealSlot), item.SortOrder, item.DishId,
            item.RecoRequestId, item.Dish.Price, item.Dish.Name, item.Dish.Restaurant?.Name,
            item.Dish.Restaurant?.Latitude, item.Dish.Restaurant?.Longitude))).ToArray(), [], roadmap.Id, roadmap.UpdatedAt, BaseRoadmapNumDays: roadmap.NumDays);
}
