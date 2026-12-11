using System.Globalization;
using ANGI.Application.Common.Models.Agent;
using FluentValidation;
using FluentValidation.Results;

namespace ANGI.Application.Common.Exceptions;

/// <summary>
/// A start date that is already past. The trip keeps no start date after it: the user asked to leave the old one, and the new one cannot be used,
/// so whatever the reply says about the date matches the state.
/// </summary>
public sealed class AgentPastStartDateException(DateOnly start, DateOnly today) : ValidationException([new ValidationFailure(nameof(AgentState.StartDate),
    $"Ngày bắt đầu {start.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)} đã qua (hôm nay là {today.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}). " +
    "Backend đã bỏ trống ngày bắt đầu của chuyến. Báo người dùng ngày đó đã qua, lịch hiện chưa có ngày bắt đầu, và hỏi họ muốn bắt đầu ngày nào.")
    { AttemptedValue = start }])
{
    public DateOnly Start { get; } = start;
}
