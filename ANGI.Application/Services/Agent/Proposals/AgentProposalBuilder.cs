using ANGI.Application.Common.Exceptions;
using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Services.Agent.Constraints;
using ANGI.Application.Services.Agent.Conversation;
using ANGI.Application.UseCases.Validators.Agent;

namespace ANGI.Application.Services.Agent.Proposals;

/// <summary>Builds immutable snapshots and enforces deterministic scope and source-item identity.</summary>
public sealed class AgentProposalBuilder
{
    /// <summary>
    /// A full draft over an existing plan that names no scope and no meals takes the meals the read step named (context.ReadScopes) as its editMeals, so
    /// every other meal keeps its dish. A draft may still reach outside them when the itinerary moved days or the trip length changed this turn.
    /// Returns the same output when nothing applies.
    /// </summary>
    public static AgentOutput WithReadScopes(AgentContext context, AgentOutput output)
    {
        // STEP-01: Keep the output when it is not a full draft over an existing plan or the read step named no meals.
        if (output.Action != "create_proposal" || context.Source is not { Items.Length: > 0 } source || context.ReadScopes.Length == 0) return output;
        // STEP-02: Keep the output when the draft names its own meals or scope.
        if (output.EditMeals is { Length: > 0 } named && !named.All(edit => edit == new AgentScope())) return output;
        if ((output.Scope ?? new AgentScope()) != new AgentScope()) return output;
        // STEP-03: Keep the output when days moved or the trip length changed this turn, since those drafts may reach other days.
        if (context.ItineraryChanged || context.State.NumDays != source.State.NumDays) return output;
        // STEP-04: Return the output bounded to the read step's meals.
        return output with { EditMeals = context.ReadScopes };
    }

    /// <summary>Applies only allowlisted deltas and preserves every item outside the effective mutation scope.</summary>
    public AgentSnapshot Build(AgentContext context, AgentOutput output)
    {
        // STEP-01: Run ValidateScope.
        ValidateScope(context, output.Scope);
        // Model đôi khi gửi các thay đổi rời (changes) mà vẫn gắn nhãn create_proposal với items rỗng (hội thoại 236): đó đúng là hình dạng patch_proposal.
        if (output.Action == "create_proposal" && output.Items is not { Length: > 0 } && output.Changes is { Length: > 0 })
            output = output with { Action = "patch_proposal", Items = [] };
        // Bữa được phép đổi: các bữa model khai báo trong editMeals, nếu có; nếu không thì cả scope của output.
        var edits = output.EditMeals is { Length: > 0 } named && !named.Any(edit => edit == new AgentScope()) ? named : null;
        // STEP-02: Prepare source, original, items through original.ToList and retainedKeys through original.Select(filtered).ToHashSet.
        var source = context.Source;
        var original = source?.Items ?? [];
        AgentItem[] dropped = [];
        // A trip made shorter this turn ("lập lịch 1 ngày ở Sơn Tây" over a 3-day plan) has no place for the dishes of the days it dropped: kept as dishes
        // outside the scope, every draft would fail the day-number check. Dishes of those days in the model's own draft are dropped too.
        if (context.State.NumDays is { } tripDays)
        {
            dropped = [.. original.Where(item => item.DayNumber > tripDays)];
            if (dropped.Length > 0) original = [.. original.Where(item => item.DayNumber <= tripDays)];
            if (output.Items?.Any(item => item.DayNumber > tripDays) == true) output = output with { Items = [.. output.Items.Where(item => item.DayNumber <= tripDays)] };
        }
        var items = original.ToList();
        var retainedKeys = original.Select(item => item.ItemKey).ToHashSet(StringComparer.Ordinal);
        // STEP-03: Reject with PROPOSAL_VERSION_CONFLICT when source exists, output.BaseProposalVersion has a value, context.ProposalVersion has a value and 1 more condition(s).
        if (source is not null && output.BaseProposalVersion.HasValue && context.ProposalVersion.HasValue &&
            output.BaseProposalVersion != context.ProposalVersion)
            throw new ConflictException("PROPOSAL_VERSION_CONFLICT", "Phiên bản đề xuất đã thay đổi.");
        // STEP-04: When output.Action is "create_proposal", run the branch below.
        if (output.Action == "create_proposal")
        {
            // STEP-05: With no plan yet, the first draft is the whole trip, never one meal of a longer trip shown as "the plan".
            // A one-day trip may name its day. The model is sent back to fetch the whole trip, with the dishes the user named in mealRequests.
            if (original.Length == 0 && (output.Scope.MealSlot is not null || output.Scope.DayNumber.HasValue && context.State.NumDays > 1))
                throw Invalid("Chưa có lịch nào: lịch đầu tiên phải lập cho cả chuyến (scope dayNumber=null, mealSlot=null) với đủ các bữa. Gọi get_recommendation scope=full, " +
                    "giữ các món người dùng nêu trong mealRequests, rồi trả create_proposal cho cả chuyến.");
            // STEP-06: Throw the error from Invalid when context.AlternativeScopes.Count > 0, context.Request.Command is not "alternative" and more.
            // A complete scoped selection is a payload shape, not permission to discard the current trip.
            // The backend merges it into the owned source and derives the actual delta below.
            // Khi có editMeals, đó mới là phạm vi được đổi; ứng viên lấy riêng từng bữa (scope=slot) vẫn đủ cho một output scope full.
            // With no plan yet nothing can be discarded: a first plan whose model also fetched alternatives for one meal (alternative=true) was refused
            // twice and the turn failed with 503 (all75-1203i, "Lập lịch ăn uống 2 ngày ở Hà Nội, ngân sách 1 triệu cả chuyến").
            if (original.Length > 0 && context.AlternativeScopes.Count > 0 && context.Request.Command != "alternative" &&
                !(edits ?? [output.Scope]).All(bound => context.AlternativeScopes.Any(scope => scope.Covers(bound))))
                throw Invalid("Phạm vi đề xuất rộng hơn phạm vi tìm phương án thay thế.");
            // STEP-07: When output.Items exists, prepare supplied, set output and 1 more action(s).
            // Model đôi khi gửi phạm vi hẹp (ví dụ ngày 4) nhưng chép kèm các món ngày khác y nguyên. Bản sao không đổi đó vô hại:
            // backend vốn giữ nguyên mọi món ngoài phạm vi, nên bỏ chúng thay vì từ chối cả đề xuất. Món ngoài phạm vi bị đổi vẫn bị từ chối.
            if (output.Items is not null)
            {
                var supplied = output.Items.Length;
                output = output with { Items = output.Items.Where(item => output.Scope.Contains(item) || !original.Any(old =>
                    old.DayNumber == item.DayNumber && old.MealSlot == item.MealSlot && old.DishId == item.DishId)).ToArray() };
                // Chỉ chép lại món ngoài phạm vi mà quên món thay thế: nói đúng lỗi để lần sửa duy nhất không phải đoán.
                if (supplied > 0 && output.Items.Length == 0)
                    throw Invalid($"Đề xuất chỉ gồm các món ngoài phạm vi {(output.Scope.DayNumber is { } day ? $"ngày {day}" : "đã chọn")}{(output.Scope.MealSlot is { } slot ? $", bữa {slot}" : "")}. Chỉ gửi món thay thế thuộc đúng phạm vi đó.");
            }
            // STEP-08: Throw the error from Invalid when output.Items is missing, output.Items.Length is 0, output.Changes is missing or 1 more condition(s).
            // Lý do này là phản hồi cho lần sửa của model (hội thoại 240, 241, 244: model gửi đề xuất không có món nào và lặp lại khi chỉ được báo "không hợp lệ").
            if (output.Items is null || output.Items.Length == 0)
                throw Invalid("create_proposal không có món nào. Gửi món mới cho từng bữa cần đổi trong items (dishId từ ứng viên đã được cấp), hoặc dùng patch_proposal với changes replace.");
            if (output.Changes is null || output.Changes.Length != 0) throw Invalid("create_proposal phải có changes=[]; món mới nằm trong items.");
            // STEP-09: Throw the error from Invalid when Select(filtered).Distinct().ToArray() has the expected shape.
            if (output.Items.Where(item => !output.Scope.Contains(item)).Select(item => $"ngày {item.DayNumber} {AgentReplyBuilder.Meal(item.MealSlot)}")
                .Distinct().ToArray() is { Length: > 0 } outOfScope)
                // Phản hồi cụ thể để lần sửa của model biết bỏ món nào, thay vì trả về đề xuất rỗng.
                throw Invalid($"Món nằm ngoài phạm vi yêu cầu ({string.Join(", ", outOfScope)}). Chỉ gửi các món thuộc phạm vi đã chọn; " +
                    "món ngoài phạm vi được giữ nguyên.");
            // STEP-10: Give a fresh key to every repeated item key.
            // Khóa món chỉ là định danh kỹ thuật: model đôi khi lặp lại một khóa cho hai bữa (hội thoại 238), nên backend đặt khóa mới cho lần lặp
            // thay vì bỏ cả lịch. Lần xuất hiện đầu giữ khóa cũ để vẫn khớp món nguồn.
            // A blank or over-long key is just as technical: it got the same refusal twice and ended the turn with 503 (Round 3, AG-14/AG-20).
            static bool Unusable(string? key) => string.IsNullOrWhiteSpace(key) || key.Length > 100;
            if (output.Items.Any(item => Unusable(item.ItemKey)) || output.Items.Select(item => item.ItemKey).Distinct(StringComparer.Ordinal).Count() != output.Items.Length)
            {
                var taken = output.Items.Select(item => item.ItemKey).Where(key => !Unusable(key)).Concat(original.Select(item => item.ItemKey)).ToHashSet(StringComparer.Ordinal);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                output = output with { Items = output.Items.Select(item =>
                {
                    if (!Unusable(item.ItemKey) && seen.Add(item.ItemKey)) return item;
                    var fresh = Enumerable.Range(2, int.MaxValue - 2).Select(n => $"{item.DayNumber}-{item.MealSlot}-{n}").First(taken.Add);
                    return item with { ItemKey = fresh };
                }).ToArray() };
            }
            // STEP-11: Prepare replaced through original.Where().ToArray.
            var replaced = original.Where(output.Scope.Contains).ToArray();
            // STEP-12: When context.Request.SelectedItemKey exists, set replaced and throw the error from Invalid when output.Items.Length is not 1 and more.
            if (context.Request.SelectedItemKey is { } selected)
            {
                replaced = original.Where(item => item.ItemKey == selected).ToArray();
                if (output.Items.Length != 1 || output.Items[0].DayNumber != replaced[0].DayNumber ||
                    output.Items[0].MealSlot != replaced[0].MealSlot)
                    throw Invalid("Đề xuất phải chỉ thay món đã chọn trong đúng ngày/bữa.");
            }
            // STEP-13: Prepare replacedKeys through replaced.Select(filtered).ToHashSet.
            var replacedKeys = replaced.Select(item => item.ItemKey).ToHashSet(StringComparer.Ordinal);
            // STEP-14: Remove the matching entries from items.
            items.RemoveAll(item => replacedKeys.Contains(item.ItemKey));
            // STEP-15: Call retainedKeys.ExceptWith.
            retainedKeys.ExceptWith(replacedKeys);
            // STEP-16: Prepare usedKeys as HashSet<string>.
            var usedKeys = new HashSet<string>(StringComparer.Ordinal);
            // STEP-17: Go through each item in output.Items.
            foreach (var item in output.Items)
            {
                // STEP-18: Prepare previous from replaced.FirstOrDefault.
                var previous = replaced.FirstOrDefault(old => old.ItemKey == item.ItemKey && !usedKeys.Contains(old.ItemKey))
                    ?? replaced.FirstOrDefault(old => !usedKeys.Contains(old.ItemKey) && old.DayNumber == item.DayNumber &&
                        old.MealSlot == item.MealSlot && old.SortOrder == item.SortOrder);
                // STEP-19: When previous exists, call usedKeys.Add.
                if (previous is not null) usedKeys.Add(previous.ItemKey);
                // STEP-20: When previous exists, source exists, previous.DishId is item.DishId and 5 more condition(s), call retainedKeys.Add, call items.Add and 1 more action(s).
                // A full snapshot may copy unaffected rows along with edited days. Only fresh selections
                // consume new ranking provenance; an exact, unaffected copy keeps its original metadata.
                if (previous is not null && source is not null && previous.DishId == item.DishId &&
                    previous.DayNumber == item.DayNumber && previous.MealSlot == item.MealSlot && previous.SortOrder == item.SortOrder &&
                    !AgentScopedPlanning.RequiresRefresh(source.State, context.State, previous) &&
                    !context.Grants.Any(grant => (!grant.DayNumber.HasValue || grant.DayNumber == item.DayNumber) &&
                        (grant.MealSlot is null || grant.MealSlot == item.MealSlot) && grant.DishIds.Contains(item.DishId) &&
                        AgentScopedPlanning.Fingerprint(grant.Constraints, item.DayNumber, item.MealSlot) ==
                        AgentScopedPlanning.Fingerprint(context.State, item.DayNumber, item.MealSlot)))
                {
                    retainedKeys.Add(previous.ItemKey);
                    items.Add(previous);
                    continue;
                }
                // STEP-21: Add the built entries to items.
                // Một món mới không khớp khóa nào có thể nhận khóa của món nguồn cùng bữa, trùng với khóa model đặt cho món khác (hội thoại 241): đặt khóa mới.
                var built = Clean(previous is null ? item : item with { ItemKey = previous.ItemKey }, previous);
                if (items.Any(existing => existing.ItemKey == built.ItemKey))
                    built = built with { ItemKey = Enumerable.Range(2, int.MaxValue - 2).Select(n => $"{built.DayNumber}-{built.MealSlot}-{n}")
                        .First(key => items.All(existing => existing.ItemKey != key) && output.Items.All(other => other.ItemKey != key)) };
                items.Add(built);
            }
        }
        else if (output.Action == "patch_proposal")
        {
            if (source is null) throw Invalid("Không có lịch nguồn để chỉnh sửa; dùng create_proposal cho lịch mới.");
            if (output.Changes is null || output.Changes.Length == 0 || output.Items is null || output.Items.Length != 0)
                throw Invalid("patch_proposal phải có changes không rỗng và items=[]; mỗi change gồm type, targetItemKey và item. Backend tự ghép thành proposal đầy đủ.");
            if (context.ProposalVersion.HasValue && output.BaseProposalVersion != context.ProposalVersion)
                throw new ConflictException("PROPOSAL_VERSION_CONFLICT", "Phiên bản đề xuất đã thay đổi.");
            var touched = new HashSet<string>();
            foreach (var change in output.Changes)
            {
                if (change is null || change.Type is not ("add" or "replace" or "remove" or "move")) throw Invalid("Thao tác sửa không hợp lệ.");
                // A change may still name a dish of a day the shorter trip dropped: removing it is already done, and moving it to a kept day
                // (the days after a removed day shift one earlier) places it there.
                var target = change.TargetItemKey is null ? null : items.SingleOrDefault(x => x.ItemKey == change.TargetItemKey) ??
                    (change.Type is "remove" or "move" ? dropped.SingleOrDefault(x => x.ItemKey == change.TargetItemKey) : null);
                if (change.Type == "add")
                {
                    if (context.Request.SelectedItemKey is not null || change.TargetItemKey is not null || change.Item is null || !output.Scope.Contains(change.Item)) throw Invalid("Món thêm không hợp lệ.");
                    // A new dish has no key or place in its meal yet, and the model often sends none (tripfix-1: "thêm một bữa ăn vặt" failed twice
                    // on a missing itemKey and the turn ended in 503). The backend gives it a free key and the next position in that meal.
                    var addition = change.Item;
                    if (string.IsNullOrWhiteSpace(addition.ItemKey))
                        addition = addition with { ItemKey = Enumerable.Range(1, int.MaxValue - 1).Select(n => $"{addition.DayNumber}-{addition.MealSlot}-add{n}")
                            .First(key => items.All(item => item.ItemKey != key)) };
                    var meal = items.Where(item => item.DayNumber == addition.DayNumber && item.MealSlot == addition.MealSlot).ToArray();
                    if (meal.Any(item => item.SortOrder == addition.SortOrder)) addition = addition with { SortOrder = (short)(meal.Max(item => item.SortOrder) + 1) };
                    items.Add(Clean(addition, null));
                    continue;
                }
                if (target is null || !output.Scope.Contains(target) || !touched.Add(target.ItemKey)) throw Invalid("Tham chiếu món không rõ hoặc ngoài phạm vi.");
                if (context.Request.SelectedItemKey is { } selected && selected != target.ItemKey) throw Invalid("Món sửa khác lựa chọn đang xác nhận.");
                items.Remove(target);
                if (change.Type is "remove" or "replace") retainedKeys.Remove(target.ItemKey);
                if (change.Type == "remove")
                {
                    if (change.Item is not null) throw Invalid("Thao tác xóa không nhận món mới.");
                    continue;
                }
                if (change.Item is null || !output.Scope.Contains(change.Item)) throw Invalid("Món thay thế ngoài phạm vi.");
                if (change.Type == "move" && change.Item.DishId != target.DishId) throw Invalid("Thao tác di chuyển không được đổi món.");
                // The checked target, rather than a redundant model field, owns identity during replacement or movement.
                items.Add(Clean(change.Item with { ItemKey = target.ItemKey }, target));
            }
        }
        else throw Invalid("Kiểu đề xuất không hợp lệ.");

        // Sửa lịch đã có: model khai báo các bữa nó đọc được là cần đổi (editMeals). Mọi bữa khác lấy lại từ nguồn, kể cả khi model gửi scope full
        // rồi đổi thêm bữa người dùng không nhắc (hội thoại 214: nhờ đổi tối ngày 1 và trưa ngày 2, bữa sáng ngày 1 cũng bị đổi theo gợi ý cả ngày).
        // Backend không từ chối: người dùng vẫn nhận bản nháp, chỉ là bữa ngoài danh sách được giữ nguyên.
        if (original.Length > 0 && edits is not null)
        {
            // A day the source plan does not reach yet (a day added to the trip) has nothing to keep, so its meals are new, never "outside the edit".
            var lastSourceDay = original.Max(item => item.DayNumber);
            bool Named(AgentItem item) => edits.Any(edit => edit.Contains(item)) || item.DayNumber > lastSourceDay;
            var kept = original.Where(item => !Named(item)).OrderBy(x => x.ItemKey).ToArray();
            if (!kept.SequenceEqual(items.Where(item => !Named(item)).OrderBy(x => x.ItemKey)))
            {
                context.RestoredMeals = items.Where(item => !Named(item)).Except(kept).Concat(kept.Except(items))
                    .Select(item => new AgentScope(item.DayNumber, item.MealSlot)).Distinct().ToArray();
                items = items.Where(Named).Concat(kept).ToList();
                retainedKeys.UnionWith(kept.Select(item => item.ItemKey));
            }
        }

        // STEP-22: Prepare outside through Where(filtered).OrderBy(filtered).ToArray.
        var outside = original.Where(item => !output.Scope.Contains(item)).OrderBy(x => x.ItemKey).ToArray();
        // STEP-23: Throw the error from Invalid when outside.SequenceEqual(...) does not hold.
        if (!outside.SequenceEqual(items.Where(item => !output.Scope.Contains(item)).OrderBy(x => x.ItemKey))) throw Invalid("Các món ngoài phạm vi phải được giữ nguyên.");
        // STEP-24: Throw the error from Invalid when items.Count > AgentStateValidator.MaxItems, items.Any matches the filter or Select(filtered).Distinct().Count() is not items.Count.
        // Each refusal names its reason and the keys involved, so a repair can fix exactly that instead of repeating the same output.
        var maxItems = AgentStateValidator.MaxItemsFor(context.Roadmap?.NumDays);
        if (items.Count > maxItems) throw Invalid($"Số món ({items.Count}) vượt giới hạn {maxItems}.");
        if (items.Any(x => string.IsNullOrWhiteSpace(x.ItemKey) || x.ItemKey.Length > 100)) throw Invalid("Có món thiếu itemKey hoặc itemKey dài quá 100 ký tự.");
        if (items.GroupBy(x => x.ItemKey).Where(group => group.Count() > 1).Select(group => group.Key).ToArray() is { Length: > 0 } repeated)
            throw Invalid($"Khóa món bị trùng: {string.Join(", ", repeated.Take(5))}. Mỗi món cần một itemKey riêng; món giữ nguyên dùng đúng khóa của món nguồn.");
        // STEP-25: When context.Request.Command is "alternative", prepare excluded through original.Where().Select(filtered).ToHashSet and more.
        if (context.Request.Command == "alternative")
        {
            var excluded = original.Where(output.Scope.Contains).Select(x => x.DishId).ToHashSet();
            if (items.Where(output.Scope.Contains).Any(x => excluded.Contains(x.DishId))) throw Invalid("Chưa đủ món để tạo phương án khác; cần làm rõ điều kiện.");
        }
        // STEP-26: For each alternative in context.AlternativeScopes, prepare excluded through original.Where().Select(filtered).ToHashSet and more.
        // With no plan yet there is no old dish to replace (see STEP-05).
        foreach (var alternative in original.Length > 0 ? context.AlternativeScopes : [])
        {
            var excluded = original.Where(alternative.Contains).Select(item => item.DishId).ToHashSet();
            // Candidate search scope is read-only: it must not force replacing untouched meals or side dishes.
            var replacements = items.Where(item => alternative.Contains(item) && output.Scope.Contains(item) &&
                original.All(old => old.ItemKey != item.ItemKey || old.DishId != item.DishId)).ToArray();
            if (replacements.Length == 0 || replacements.Any(item => excluded.Contains(item.DishId)))
                throw Invalid("Phương án thay thế cần có món mới khác món cũ; giữ nguyên các món không được yêu cầu sửa.");
        }
        // STEP-27: Prepare grants through Select(filtered).Where(filtered).ToArray.
        // Keep authorization for selected items; full issued candidate sets remain in the durable tool transcript.
        var grants = (source?.Grants ?? []).Concat(context.Grants).Select(grant => grant with
        {
            DishIds = grant.DishIds.Where(id => items.Any(item => item.DishId == id &&
                (!grant.DayNumber.HasValue || grant.DayNumber == item.DayNumber) && (grant.MealSlot is null || grant.MealSlot == item.MealSlot))).ToArray()
        }).Where(grant => grant.DishIds.Length > 0).ToArray();
        // STEP-28: Return a new AgentSnapshot.
        return new AgentSnapshot(context.State, AgentJson.OrderItems(items), grants,
            context.Roadmap?.Id, context.Roadmap?.UpdatedAt, Delta(original, items), output.Scope,
            original.Where(old => retainedKeys.Contains(old.ItemKey) &&
                items.Any(item => item.ItemKey == old.ItemKey && item.DishId == old.DishId)).ToArray(), BaseRoadmapNumDays: context.Roadmap?.NumDays,
            Basis: AgentPlanBasis.Of(items, grants));
    }

    // Mỗi món trong nguồn gửi cho model tốn khoảng 100 token ở mọi lần gọi; quá mức này chỉ gửi các ngày tin nhắn nhắc tới.
    private const int MaxPromptItems = 60;

    /// <summary>
    /// The plan as the model reads it: the long-plan cut when there is one, and never the grants, which only the backend reads; with them, each holding a copy
    /// of the trip state, the context would grow past what the provider accepts.
    /// </summary>
    public static AgentSnapshot? ForPrompt(AgentContext context) => (context.PromptSource ?? context.Source) is { } source ? source with { Grants = [] } : null;

    /// <summary>
    /// The grants a stored proposal keeps: for each item only the grant confirm will match (same day, meal and dish, and the item's ranking request and
    /// fingerprint when it has one), each without the suggestion lists in its state, which neither the fingerprint nor the issued-condition checks read.
    /// </summary>
    /// <remarks>
    /// Every turn appends its grants to the source's, each with a full copy of the trip state, and most of that copy is offeredLists and offeredDishes, so
    /// keeping all of it makes a proposal grow with every turn. The grants stay: confirm and save need them to prove each dish came from a ranking.
    /// </remarks>
    public static AgentCandidateGrant[] StoredGrants(AgentSnapshot snapshot)
    {
        // STEP-01: For each item, find the last grant the confirm check accepts and remember the dish under that grant.
        var kept = new Dictionary<int, HashSet<int>>();
        foreach (var item in snapshot.Items)
        {
            var index = Array.FindLastIndex(snapshot.Grants, grant => (!grant.DayNumber.HasValue || grant.DayNumber == item.DayNumber) &&
                (grant.MealSlot is null || grant.MealSlot == item.MealSlot) && grant.DishIds.Contains(item.DishId) &&
                (item.RankingFingerprint is null || grant.RequestId == item.RequestId &&
                    AgentScopedPlanning.Fingerprint(grant.Constraints, item.DayNumber, item.MealSlot) == item.RankingFingerprint));
            if (index < 0) continue;
            if (!kept.TryGetValue(index, out var dishes)) kept[index] = dishes = [];
            dishes.Add(item.DishId);
        }
        // STEP-02: Return the matched grants in their order, with only the matched dishes and without the suggestion lists.
        return snapshot.Grants.Select((grant, index) => kept.TryGetValue(index, out var dishes)
                ? grant with { DishIds = grant.DishIds.Where(dishes.Contains).ToArray(),
                    Constraints = grant.Constraints with { OfferedLists = null, OfferedDishes = null, LastSuggestion = null } }
                : null)
            .OfType<AgentCandidateGrant>().ToArray();
    }

    /// <summary>
    /// A long plan cut to the days the read step said this message is about (context.ReadScopes), the moved days, the selected dish's day and the focused day;
    /// null when the whole source fits, so short plans reach the model whole. Before the read step it holds only the selected and focused days: the read
    /// step finds the day of a dish the user names in sourceDishes. The message's words are never read here.
    /// </summary>
    public static AgentSnapshot? PromptSource(AgentContext context)
    {
        // STEP-01: Return null early when the whole source fits.
        if (context.Source is not { } source || source.Items.Length <= MaxPromptItems) return null;
        // STEP-02: Prepare the days from the read step's scopes, the moved days, the selected dish and the focused day.
        var days = context.ReadScopes.Where(scope => scope.DayNumber.HasValue).Select(scope => scope.DayNumber!.Value).Concat(context.MovedDays)
            .Concat(source.Items.Where(item => item.ItemKey == context.Request.SelectedItemKey).Select(item => item.DayNumber)).ToHashSet();
        if (context.State.FocusDay is { } focus) days.Add(focus);
        // STEP-03: Return a copy of source with only those days.
        return source with { Items = source.Items.Where(item => days.Contains(item.DayNumber)).ToArray(),
            Grants = [], Changes = null, RetainedItems = null, DishNotes = null, DaySummaries = null };
    }

    /// <summary>A long trip whose whole plan this turn searched for: the backend assembles it, because the model could not write that many items in one reply.</summary>
    public static bool AssemblesWholeTrip(AgentContext context)
    {
        // STEP-01: Return false early when AgentScopedPlanning.IsLongTrip(context.State) does not hold, context.Grants.Count is 0, context.Exchanges.Count is 0 or 1 more condition(s).
        if (!AgentScopedPlanning.IsLongTrip(context.State) || context.Grants.Count == 0 || context.Exchanges.Count == 0 ||
            !context.Exchanges[^1].Calls.Any(call => call.Name == "get_recommendation" && call.Arguments.TryGetProperty("scope", out var scope) && scope.GetString() == "full")) return false;
        // STEP-02: Return true for a new plan, or over a plan when the read step named no day or meal and no day moved (the message's words are not read here).
        return context.Source is not { Items.Length: > 0 } || context.ReadScopes.Length == 0 && !context.ItineraryChanged;
    }

    /// <summary>
    /// Fills a new plan from the candidates already issued this turn, best ranked first, when the model could not submit a usable one.
    /// Null when an existing plan or a narrowed scope is involved, or when a position has no candidate; validation still checks the result.
    /// A long trip may replace an existing plan and also draws on the reserve list; when every candidate of a meal is used, the least used comes back.
    /// </summary>
    public static AgentOutput? Assemble(AgentContext context, bool longTrip = false)
    {
        // STEP-01: Prepare state.
        var state = context.State;
        // STEP-02: Return null early when (longTrip is false and context.Source has the expected shape), context.AlternativeScopes.Count > 0 and more.
        if (!longTrip && context.Source is { Items.Length: > 0 } || context.AlternativeScopes.Count > 0 || state.FocusDay.HasValue ||
            context.Request.ConfirmedState?.FocusDay is not null || context.Request.SelectedItemKey is not null) return null;
        // STEP-03: Prepare meals from AgentStateValidator.Meals.Where, grants, used as Dictionary<int, int> and items as List<AgentItem>.
        var meals = state.MealSlots.Length > 0 ? AgentStateValidator.Meals.Where(state.MealSlots.Contains).ToArray() : ["breakfast", "lunch", "dinner"];
        AgentCandidateGrant[] grants = longTrip ? [.. context.Grants, .. context.ReserveGrants] : [.. context.Grants];
        var used = new Dictionary<int, int>();
        var items = new List<AgentItem>();
        // STEP-04: While day <= state.NumDays ?? 0, go through each meal in meals.
        for (short day = 1; day <= (state.NumDays ?? 0); day++)
            foreach (var meal in meals)
            {
                if (longTrip && state.SkippedMeals?.Contains(new(day, meal)) == true) continue;
                var fingerprint = AgentScopedPlanning.Fingerprint(state, day, meal);
                var options = grants.Where(grant => (!grant.DayNumber.HasValue || grant.DayNumber == day) && (grant.MealSlot is null || grant.MealSlot == meal) &&
                        AgentScopedPlanning.Fingerprint(grant.Constraints, day, meal) == fingerprint)
                    .SelectMany(grant => grant.DishIds).ToArray();
                var pick = options.Where(id => !used.ContainsKey(id)).Select(id => (int?)id).FirstOrDefault();
                if (pick is null && longTrip && options.Length > 0) pick = options.MinBy(id => used[id]);
                if (pick is not { } dishId) return null;
                used[dishId] = used.GetValueOrDefault(dishId) + 1;
                items.Add(new($"day{day}-{meal}", null, day, meal, 0, dishId));
            }
        // STEP-05: Return one of two results depending on items.Count is 0.
        return items.Count == 0 ? null : new AgentOutput { Action = "create_proposal", Reply = "", Items = items.ToArray() };
    }

    /// <summary>
    /// Puts back on each meal the backend arranged this turn (context.ArrangedPicks, i.e. suggestedDays) the dish it arranged, when the model's draft holds another one
    /// there: the model copied day 1's dishes into day 3. A meal the user named a dish or restaurant for keeps the model's dish; a meal the draft
    /// leaves empty gets the arranged dish unless it is a skipped meal; every other row (other days, side dishes) stays. Returns the rows and how many it changed.
    /// </summary>
    public static (AgentItem[] Items, int Changed) AlignToArranged(AgentContext context, AgentOutput output)
    {
        // STEP-01: Nothing arranged this turn leaves the draft as it is.
        var items = output.Items;
        if (context.ArrangedPicks.Count == 0) return (items, 0);
        var state = context.State;
        var rows = items.ToList();
        var changed = 0;
        // STEP-02: Go through each arranged meal and keep its arranged dish there.
        foreach (var ((day, meal), dishId) in context.ArrangedPicks.OrderBy(pair => pair.Key.DayNumber).ThenBy(pair => Array.IndexOf(AgentStateValidator.Meals, pair.Key.MealSlot)))
        {
            // Only meals inside the draft's own boundary: its scope, and the meals it says it edits.
            var position = new AgentScope(day, meal);
            if (!(output.Scope ?? new AgentScope()).Covers(position) || output.EditMeals is { Length: > 0 } edits && !edits.Any(edit => edit.Covers(position))) continue;
            if (state.MealRequests.Any(request => (request.DayNumber is null || request.DayNumber == day) && (request.MealSlot is null || request.MealSlot == meal) &&
                (request.DishName is not null || request.DishId is not null || request.RestaurantName is not null))) continue;
            var here = rows.Where(row => row.DayNumber == day && row.MealSlot == meal).OrderBy(row => row.SortOrder).ToArray();
            if (here.Any(row => row.DishId == dishId)) continue;
            if (here.Length == 0)
            {
                if (state.SkippedMeals?.Contains(new AgentScope(day, meal)) == true) continue;
                rows.Add(new($"day{day}-{meal}", null, day, meal, 0, dishId));
            }
            else rows[rows.IndexOf(here[0])] = here[0] with { DishId = dishId, Price = 0, DishName = null, RestaurantName = null, Latitude = null, Longitude = null, RequestId = null, RankingFingerprint = null };
            changed++;
        }
        // STEP-03: Return the rows and the count.
        return ([.. rows], changed);
    }

    /// <summary>
    /// The whole plan from this turn's arrangement, one arranged dish per meal of every day; null when a meal of the trip has none, a meal was left empty for
    /// distance, or the turn edits a narrowed scope. Used when the model asks for the same ranking again instead of drafting, so the turn still ends with
    /// the plan it fetched.
    /// </summary>
    public static AgentOutput? FromArranged(AgentContext context)
    {
        // STEP-01: Return null early when there is nothing to assemble or the plan needs the model's words (far meals, alternatives, a focused meal).
        var state = context.State;
        if (context.ArrangedPicks.Count == 0 || context.FarMeals.Count > 0 || context.AlternativeScopes.Count > 0 || state.NumDays is not { } days ||
            state.FocusDay.HasValue || context.Request.SelectedItemKey is not null) return null;
        // STEP-02: One arranged dish per meal of every day, in day and meal order.
        var meals = state.MealSlots.Length > 0 ? AgentStateValidator.Meals.Where(state.MealSlots.Contains).ToArray() : ["breakfast", "lunch", "dinner"];
        var items = new List<AgentItem>();
        for (short day = 1; day <= days; day++)
            foreach (var meal in meals)
            {
                if (state.SkippedMeals?.Contains(new AgentScope(day, meal)) == true) continue;
                if (!context.ArrangedPicks.TryGetValue((day, meal), out var dishId)) return null;
                items.Add(new($"day{day}-{meal}", null, day, meal, 0, dishId));
            }
        // STEP-03: Return the draft; the orchestrator gives it the plan template and the builder and validator check it as any draft.
        return items.Count == 0 ? null : new AgentOutput { Action = "create_proposal", Reply = "", Items = [.. items] };
    }

    /// <summary>
    /// The best-ranked dish issued this turn for this exact day, meal and condition, preferring one not in <paramref name="used"/>; null when none was issued.
    /// It fills a meal whose dish was made up, or kept from a plan that no longer fits, so the draft stays complete without another model call or a question.
    /// </summary>
    public static int? IssuedDish(AgentState state, IEnumerable<AgentCandidateGrant> grants, short day, string meal, IReadOnlySet<int> used)
    {
        // STEP-01: Prepare the dishes issued for this day and meal under the same ranking inputs, best ranked first.
        var fingerprint = AgentScopedPlanning.Fingerprint(state, day, meal);
        var options = grants.Where(grant => (!grant.DayNumber.HasValue || grant.DayNumber == day) && (grant.MealSlot is null || grant.MealSlot == meal) &&
                AgentScopedPlanning.Fingerprint(grant.Constraints, day, meal) == fingerprint)
            .SelectMany(grant => grant.DishIds).ToArray();
        // STEP-02: Return the first one not used yet, or the first one when all are used.
        return options.Where(id => !used.Contains(id)).Select(id => (int?)id).FirstOrDefault() ?? options.Select(id => (int?)id).FirstOrDefault();
    }

    /// <summary>Builds a backend-derived delta from validated source identity instead of storing untrusted model metadata.</summary>
    private static AgentChange[] Delta(AgentItem[] original, List<AgentItem> items)
    {
        // STEP-01: Prepare changes through Where(filtered).Select(filtered).ToList.
        var changes = original.Where(old => items.All(item => item.ItemKey != old.ItemKey))
            .Select(old => new AgentChange("remove", old.ItemKey, null)).ToList();
        // STEP-02: For each item in items, prepare previous through original.SingleOrDefault and check whether previous is missing.
        foreach (var item in items)
        {
            var previous = original.SingleOrDefault(old => old.ItemKey == item.ItemKey);
            if (previous is null) changes.Add(new("add", null, item));
            else if (previous.DishId != item.DishId) changes.Add(new("replace", item.ItemKey, item));
            else if (previous.DayNumber != item.DayNumber || previous.MealSlot != item.MealSlot || previous.SortOrder != item.SortOrder)
                changes.Add(new("move", item.ItemKey, item));
        }
        // STEP-03: Return the result of changes.ToArray.
        return changes.ToArray();
    }

    /// <summary>Checks day/meal scope and binds UI-selected focus to the backend mutation boundary.</summary>
    public static void ValidateScope(AgentContext context, AgentScope scope)
    {
        // STEP-01: Prepare requested.
        var requested = context.Request.ConfirmedState;
        // STEP-02: Throw the error from Invalid when requested.FocusDay exists and (scope is missing and more.
        if (requested?.FocusDay is { } requestedDay && (scope is null || scope.DayNumber != requestedDay ||
            requested.FocusMeal is not null && scope.MealSlot != requested.FocusMeal))
            throw Invalid("Phạm vi khác ngày hoặc bữa đã chọn trong yêu cầu.");
        // STEP-03: Throw the error from Invalid when scope is missing, (scope.DayNumber has a value and (context.State.NumDays has no value and more.
        // A meal on every day ("bỏ bữa trưa toàn chuyến") is the whole-trip scope with only that meal's changes; saying so stops the repair repeating the same scope (AG-29).
        if (scope is { DayNumber: null, MealSlot: not null })
            throw Invalid("mealSlot cần dayNumber. Để sửa cùng một bữa ở nhiều ngày, để scope trống (cả chuyến) và chỉ gửi thay đổi của bữa đó ở từng ngày.");
        if (scope is null || scope.DayNumber.HasValue && (!context.State.NumDays.HasValue || scope.DayNumber < 1 || scope.DayNumber > context.State.NumDays) ||
            scope.MealSlot is not null && !AgentStateValidator.Meals.Contains(scope.MealSlot)) throw Invalid("Phạm vi chỉnh sửa không hợp lệ.");
        // STEP-04: Throw the error from Invalid when context.State.FocusDay has a value and more.
        if (context.State.FocusDay.HasValue && (scope.DayNumber != context.State.FocusDay ||
            context.State.FocusMeal is not null && scope.MealSlot != context.State.FocusMeal)) throw Invalid("Phạm vi khác ngày hoặc bữa đã chọn.");
        // STEP-05: When context.Request.SelectedItemKey exists, prepare item from .Items.SingleOrDefault and throw the error from Invalid when item is missing or scope does not contain item.
        if (context.Request.SelectedItemKey is { } selected)
        {
            var item = context.Source?.Items.SingleOrDefault(x => x.ItemKey == selected);
            if (item is null) throw Invalid("Không tìm thấy món đã chọn trong phạm vi.");
            // Name where the selected dish is, so the next call can target it instead of repeating the meal it edited last (Round 2, AG-27).
            if (!scope.Contains(item))
                throw Invalid($"Món đã chọn là {AgentReplyBuilder.Safe(item.DishName)} ở {AgentReplyBuilder.Meal(item.MealSlot)} ngày {item.DayNumber}: dùng phạm vi dayNumber={item.DayNumber}, mealSlot={item.MealSlot}.");
        }
    }

    /// <summary>Discards model-supplied provenance and retains feedback identity only for an unchanged dish.</summary>
    private static AgentItem Clean(AgentItem item, AgentItem? source) => new(item.ItemKey,
        source?.DishId == item.DishId ? source.SourceItemId : null, item.DayNumber, item.MealSlot, item.SortOrder,
        item.DishId, source?.DishId == item.DishId ? source.RequestId : null,
        RankingFingerprint: source?.DishId == item.DishId ? source.RankingFingerprint : null);

    /// <summary>Creates the documented deterministic rejection without changing any persisted proposal.</summary>
    private static ConflictException Invalid(string message) => new("PROPOSAL_NOT_COMMITTABLE", message);
}
