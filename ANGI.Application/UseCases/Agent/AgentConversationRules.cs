using ANGI.Application.Common.Exceptions;
using ANGI.Application.Common.Interfaces.Repositories.Agent;
using ANGI.Application.Common.Interfaces.Services.Auth;
using ANGI.Application.Common.Models.Agent;
using ANGI.Application.DTOs.Agent;
using ANGI.Domain.Entities;
using ANGI.Domain.Enums;
using FluentValidation;
using FluentValidation.Results;

namespace ANGI.Application.UseCases.Agent;

/// <summary>Shares ownership-safe resource and lease checks between Agent use cases.</summary>
public static class AgentConversationRules
{
    /// <summary>Extracts the authenticated identity without accepting a user ID from tools or requests.</summary>
    public static int UserId(ICurrentUserService user) => user.UserId ?? throw new UnauthorizedException("UNAUTHORIZED", "Bạn cần đăng nhập.");

    /// <summary>Rejects invalid numeric resource IDs through the standard validation envelope.</summary>
    public static void ValidateId(long id)
    {
        if (id <= 0) throw new ValidationException([new ValidationFailure("id", "ID phải lớn hơn 0.")]);
    }

    /// <summary>Start (UTC) of the Vietnam calendar day holding now: the daily quota refills in full at 0:00 Vietnam time.</summary>
    public static DateTime QuotaDayStart(DateTime now) => now.AddHours(7).Date.AddHours(-7);

    /// <summary>Counts what the daily admission check in SendAgentMessageUseCase counts, so the chat shows the same number.</summary>
    public static async Task<AgentQuotaDto> QuotaAsync(IAgentRepository repository, int userId, DateTime now,
        AgentLimits limits, CancellationToken ct)
    {
        var since = QuotaDayStart(now);
        var used = await repository.CountAttemptsAsync(userId, since, ct);
        return new(Math.Max(0, limits.MessagesPerDay - used), limits.MessagesPerDay, since.AddDays(1));
    }

    /// <summary>Hides missing and other-user conversations behind the same error.</summary>
    public static NotFoundException Missing() => new("CONVERSATION_NOT_FOUND", "Không tìm thấy hội thoại.");

    /// <summary>Enforces idle expiry at request time independently of the cleanup worker.</summary>
    public static void RequireActive(AgentConversation conversation, DateTime now)
    {
        if (conversation.Status != AgentConversationStatus.Active || conversation.ExpiresAt <= now)
            throw new GoneException("CONVERSATION_EXPIRED", "Hội thoại đã hết hạn. Vui lòng mở hội thoại mới.");
    }

    /// <summary>Determines whether an unexpired worker currently owns conversation mutation.</summary>
    public static bool Busy(AgentConversation conversation, DateTime now) => conversation.ProcessingAttemptId.HasValue && conversation.ProcessingUntil > now;

    /// <summary>Clears all fencing fields together after a completed, failed or revoked turn.</summary>
    public static void ClearLease(AgentConversation conversation)
    {
        conversation.ProcessingTurnId = null;
        conversation.ProcessingAttemptId = null;
        conversation.ProcessingUntil = null;
    }

    /// <summary>Compares hard trip values; navigation focus, a resolved question and the calendar start date do not change the reviewed dishes.</summary>
    public static bool SameConstraints(AgentState left, AgentState right) =>
        AgentJson.Write(CanonicalState(left) with { FocusDay = null, FocusMeal = null, PendingQuestion = null, StartDate = null }) ==
        AgentJson.Write(CanonicalState(right) with { FocusDay = null, FocusMeal = null, PendingQuestion = null, StartDate = null });

    /// <summary>Normalizes equivalent set, province and numeric representations for retry hashing and constraint comparison.</summary>
    public static AgentState CanonicalState(AgentState state) => state with
    {
        Province = state.Province?.Trim().ToUpperInvariant(), Title = state.Title.Trim(),
        TagIds = state.TagIds.Order().ToArray(), ExcludeTagIds = state.ExcludeTagIds.Order().ToArray(),
        TasteTargets = state.TasteTargets.OrderBy(x => x.Dimension, StringComparer.Ordinal).ToArray(),
        TasteOverrides = state.TasteOverrides.OrderBy(x => x.DayNumber).ThenBy(x => x.MealSlot, StringComparer.Ordinal)
            .Select(x => x with { Targets = x.Targets.OrderBy(t => t.Dimension, StringComparer.Ordinal).ToArray() }).ToArray(),
        MealRequests = state.MealRequests.OrderBy(x => x.DayNumber).ThenBy(x => x.MealSlot, StringComparer.Ordinal)
            .Select(x => x with { DishName = AgentScopedPlanning.Normalize(x.DishName), RestaurantName = AgentScopedPlanning.Normalize(x.RestaurantName),
                TagIds = x.TagIds.Order().ToArray() }).ToArray(),
        MealSlots = state.MealSlots.Order(StringComparer.Ordinal).ToArray(),
        BudgetAmount = Number(state.BudgetAmount), MaxPricePerMeal = Number(state.MaxPricePerMeal),
        OriginLatitude = Number(state.OriginLatitude), OriginLongitude = Number(state.OriginLongitude), RadiusKm = Number(state.RadiusKm),
        DayAreas = state.DayAreas is { Length: > 0 } areas ? areas.OrderBy(x => x.DayNumber).Select(x => x with { Latitude = Number(x.Latitude)!.Value,
            Longitude = Number(x.Longitude)!.Value, RadiusKm = Number(x.RadiusKm)!.Value }).ToArray() : null,
        PendingDayArea = null, NamedAreaLabel = null, WidenedMeals = null, PendingStateChange = null, PendingPlanningRequest = null, PendingSave = null, DishOffered = null, PlanningIntake = null, SourceRoadmapUpdatedAt = null, HistoryStartSequence = null, TranscriptStartSequence = null, LastSuggestion = null, OfferedLists = null,
        ReplacedDishNames = null,
        // Backend-owned memory of what the chat showed (a dish suggestion, a branch question, a budget offer) is no trip constraint:
        // "gợi ý các món ở Hồ Gươm" after a replan must not stop the user saving the plan on the card.
        OfferedDishes = null, CatalogChoices = null, BudgetOffer = null
    };

    /// <summary>Removes insignificant decimal scale while preserving the exact numeric value.</summary>
    private static decimal? Number(decimal? value) => value.HasValue ? decimal.Parse(value.Value.ToString("G29", System.Globalization.CultureInfo.InvariantCulture),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) : null;
}
