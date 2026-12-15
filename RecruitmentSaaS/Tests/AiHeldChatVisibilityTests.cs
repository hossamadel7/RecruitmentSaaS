using RecruitmentSaaS.Services;
using Xunit;

namespace RecruitmentSaaS.Tests;

/// <summary>Owner's rule: a chat the AI holds is invisible to sales until the AI hands it over; admins still watch it.</summary>
public sealed class AiHeldChatVisibilityTests
{
    private static readonly Guid Account = Guid.NewGuid(), Leader = Guid.NewGuid(), Agent = Guid.NewGuid(), Ai = Guid.NewGuid();
    private static WhatsAppVisibility TeamLeader() => new([Leader, Agent], Leader, teamAccountIds: [Account]);
    private static WhatsAppVisibility Salesperson() => new([Agent], null);
    private static WhatsAppVisibility Admin() => new(null, null, allWaiting: true);

    [Fact]
    public void Team_leaders_and_salespeople_cannot_see_a_chat_the_AI_holds()
    {
        Assert.False(WhatsAppScope.CanSee(TeamLeader(), null, Leader, Account, Ai));
        Assert.False(WhatsAppScope.CanSee(Salesperson(), null, Leader, Account, Ai));
    }

    [Fact]
    public void Admins_still_see_the_AI_chats()
        => Assert.True(WhatsAppScope.CanSee(Admin(), null, Leader, Account, Ai));

    [Fact]
    public void Once_handed_to_a_salesperson_the_chat_is_visible_again()
    {
        Assert.True(WhatsAppScope.CanSee(Salesperson(), Agent, null, Account));
        Assert.True(WhatsAppScope.CanSee(TeamLeader(), null, Leader, Account));   // a team's ordinary waiting chat
    }

    [Fact]
    public void Held_by_AI_means_an_AI_owner_and_no_salesperson()
    {
        Assert.True(WhatsAppScope.IsHeldByAi(null, Ai));
        Assert.False(WhatsAppScope.IsHeldByAi(Agent, Ai));
        Assert.False(WhatsAppScope.IsHeldByAi(null, null));
    }
}
