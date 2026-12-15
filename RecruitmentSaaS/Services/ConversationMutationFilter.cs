using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using RecruitmentSaaS.Data;
using System.Security.Claims;

namespace RecruitmentSaaS.Services;

/// <summary>Serialize staff sends with intake and future controlled dispatch. Authorization is checked before takeover.</summary>
public sealed class ConversationMutationFilter(RecruitmentCrmContext db, AiSalesControlService controls) : IAsyncActionFilter
{
    private static readonly HashSet<string> Sends = new() { "SendMessage", "SendMedia", "Forward", "SendTemplate", "Assign" };
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.RouteData.Values["controller"]?.ToString() != "Conversations" ||
            !Sends.Contains(context.RouteData.Values["action"]?.ToString() ?? "") ||
            !context.ActionArguments.TryGetValue("id", out var value) || value is not Guid id)
        { await next(); return; }
        await using var gate = await ConversationLock.AcquireAsync(db, "conversation:" + id, context.HttpContext.RequestAborted);
        var chat = await db.WhatsAppConversations.SingleOrDefaultAsync(c => c.Id == id);
        var user = context.HttpContext.User;
        if (chat == null || !Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var actor))
        { await next(); return; }
        var visibility = await WhatsAppScope.ForUserAsync(db, user.FindFirstValue(ClaimTypes.Role), actor);
        if (!await db.WhatsAppConversations.ApplyVisibility(visibility).AnyAsync(c => c.Id == id))
        {
            // A salesperson reaching a chat the AI holds gets a clear reason, not an unexplained error.
            context.Result = WhatsAppScope.IsHeldByAi(chat.AssignedSalesAgentId, chat.AssignedAiSalesAgentId)
                ? new ObjectResult(new { error = WhatsAppScope.HeldByAiMessage, heldByAi = true }) { StatusCode = 403 }
                : new ForbidResult();
            return;
        }
        var transfer = context.RouteData.Values["action"]?.ToString() == "Assign";
        if (transfer && !WhatsAppAuthorization.CanAssignOrTransfer(user.FindFirstValue(ClaimTypes.Role)))
        { context.Result = new ForbidResult(); return; }
        await controls.TakeOverLockedAsync(chat, actor, "Staff initiated an inbox message or assignment.", context.HttpContext.RequestAborted);
        // Transferring an AI-handled chat to a person ends the AI assignment in the same step.
        if (transfer && chat.AssignedAiSalesAgentId != null && !await controls.ReleaseLockedAsync(chat, actor,
                "Transferred from the inbox to a staff member.", context.HttpContext.RequestAborted))
            chat.AssignedAiSalesAgentId = null;
        await db.SaveChangesAsync(context.HttpContext.RequestAborted);
        await next();
    }
}
