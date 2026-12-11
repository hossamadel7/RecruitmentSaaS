using System;
using System.Collections.Generic;

namespace RecruitmentSaaS.Models.Entities;

public partial class WhatsAppContact
{
    public Guid Id { get; set; }

    public string? Name { get; set; }

    public string WhatsAppPhoneNumber { get; set; } = null!;

    /// <summary>Meta's wa_id for this contact, when it differs from the plain phone number.</summary>
    public string? WhatsAppUserId { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }

    public DateTime? LastSeenAt { get; set; }

    /// <summary>
    /// CRM-level block. Meta Cloud API has no contact-block endpoint, so inbound messages are
    /// retained only in the blocked archive while every outbound path is rejected.
    /// </summary>
    public bool IsBlocked { get; set; }

    public DateTime? BlockedAt { get; set; }

    public Guid? BlockedByUserId { get; set; }

    public virtual ICollection<WhatsAppConversation> WhatsAppConversations { get; set; } = new List<WhatsAppConversation>();
}
