using ANGI.Application.Services.Agent.Conversation;
using ANGI.UnitTests.Application.Services.Agent;
using FluentAssertions;

namespace ANGI.UnitTests.Application.Services.Agent.Conversation;

/// <summary>Verifies that no slot the backend fills is ever shown to the user as raw braces when the turn had no data for it.</summary>
public sealed class AgentReplySlotsTests
{
    // TEST-01: A reply without a backend slot is returned as is, including other braces and an empty reply.
    /// <summary>Ordinary replies, and braces that are not backend slots, are never changed.</summary>
    [Theory]
    [InlineData("Mình chưa tìm thấy món đó trên ANGI ở Hà Nội.")]
    [InlineData("Giá {khoảng} 50k nhé {foo}.")]
    [InlineData("")]
    public void Clean_NoSlot_ReturnsReplyUnchanged(string reply)
    {
        // STEP-01: Clean the reply without a draft.
        var (cleaned, dropped) = AgentReplySlots.Clean(reply, null);

        // STEP-02: Assert the reply is unchanged and nothing was dropped.
        cleaned.Should().Be(reply);
        dropped.Should().BeEmpty();
    }

    // TEST-02: The list slot alone is removed and the sentence before it stays, written tight or loose ("{ dishes }").
    /// <summary>A search that found no dish keeps the model's "not found" sentence without the empty list slot.</summary>
    [Theory]
    [InlineData("Mình chưa tìm thấy bánh căn Phan Rang trên ANGI ở Hà Nội. {dishes}")]
    [InlineData("Mình chưa tìm thấy bánh căn Phan Rang trên ANGI ở Hà Nội. { dishes }")]
    public void Clean_ListSlot_DropsOnlyTheSlot(string reply)
    {
        // STEP-01: Clean the reply without a draft.
        var (cleaned, dropped) = AgentReplySlots.Clean(reply, null);

        // STEP-02: Assert only the sentence stays and the list slot is reported.
        cleaned.Should().Be("Mình chưa tìm thấy bánh căn Phan Rang trên ANGI ở Hà Nội.");
        dropped.Should().Equal("dishes");
    }

    // TEST-03: A sentence holding a fact slot (plan slots, the meal price share, a dish beyond the list, meals or address) is removed whole; the other sentences stay.
    /// <summary>A sentence that would read "khoảng , đồng" is dropped instead of shown half empty.</summary>
    [Theory]
    [InlineData("Mình thêm {changes} nhé, tổng giờ khoảng {total}. Bạn xem lại nhé!", "changes")]
    [InlineData("Lịch {numDays} ngày ở {place} xong rồi. Bạn xem lại nhé!", "numDays")]
    [InlineData("Mỗi bữa sẽ có khoảng {perMealCap} đồng. Bạn xem lại nhé!", "perMealCap")]
    [InlineData("Món thứ tư là {name4} ở {restaurant4}. Bạn xem lại nhé!", "name4")]
    [InlineData("Phở hợp {meals1} ở {address2}. Bạn xem lại nhé!", "meals1")]
    public void Clean_FactSlot_DropsItsSentence(string reply, string firstSlot)
    {
        // STEP-01: Clean the reply without a draft.
        var (cleaned, dropped) = AgentReplySlots.Clean(reply, null);

        // STEP-02: Assert only the sentence without a slot stays and the first slot is reported.
        cleaned.Should().Be("Bạn xem lại nhé!");
        dropped.Should().Contain(firstSlot);
    }

    // TEST-04: In a list, only the line holding an unfilled slot goes; the opening, the filled lines and the closing keep their own lines.
    /// <summary>A list where the model wrote one dish too many keeps every real dish.</summary>
    [Fact]
    public void Clean_ListLineWithSlot_DropsOnlyThatLine()
    {
        // STEP-01: Prepare a list with one filled line and one line pointing at a dish that does not exist.
        const string reply = "Mình gợi ý vài món nè:\n- Phở bò ở Quán A, khoảng 50.000 đồng\n- {name2} ở {restaurant2}, khoảng {price2}\nBạn chọn món nào nhé?";

        // STEP-02: Clean the reply without a draft.
        var (cleaned, _) = AgentReplySlots.Clean(reply, null);

        // STEP-03: Assert the opening, the filled line and the closing stay, each on its own line.
        cleaned.Should().Be("Mình gợi ý vài món nè:\n- Phở bò ở Quán A, khoảng 50.000 đồng\nBạn chọn món nào nhé?");
    }

    // TEST-05: When nothing is left, a turn without a draft gets the plain fallback answer and a turn with a draft gets the draft's own summary.
    /// <summary>The user never receives an empty message because every sentence held a slot.</summary>
    [Fact]
    public void Clean_NothingLeft_UsesBackendWording()
    {
        // STEP-01: Prepare a reply made only of slots and a draft with one item.
        const string reply = "Mình thêm {changes} nhé, tổng giờ khoảng {total}.";
        var snapshot = AgentTestData.Snapshot(AgentTestData.Item());

        // STEP-02: Clean the reply without and with the draft.
        var (withoutDraft, _) = AgentReplySlots.Clean(reply, null);
        var (withDraft, _) = AgentReplySlots.Clean(reply, snapshot);

        // STEP-03: Assert the fallback answer without a draft and the draft summary with one, neither holding a brace.
        withoutDraft.Should().Be(AgentReplyBuilder.AnswerUnavailable);
        withDraft.Should().Be(AgentReplyBuilder.Proposal(snapshot)).And.NotContain("{");
    }
}
