using System;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Crm.Contracts;

/// <summary>What another module or the customer's own product gives when it creates a lead (PRD K1, L1). At least a name or an e-mail address is required; nothing else is.</summary>
/// <param name="Name">The name of the person.</param>
/// <param name="Email">The e-mail address.</param>
/// <param name="Phone">The phone number.</param>
/// <param name="CompanyName">The name of the company, as text.</param>
/// <param name="Country">An ISO 3166-1 alpha-2 country code.</param>
/// <param name="Language">The preferred language, a BCP 47 tag.</param>
/// <param name="Source">A code of the tenant's list of lead sources; <c>other</c> when empty.</param>
/// <param name="Note">A free note.</param>
/// <param name="OwnerId">An active user who owns the lead; the caller owns it when empty (PRD L6).</param>
public sealed record NewLead(string? Name, string? Email, string? Phone = null, string? CompanyName = null, string? Country = null, string? Language = null, string? Source = null, string? Note = null, Guid? OwnerId = null);

/// <summary>
/// What other modules may use of the CRM (PRD K1, ADR 0009): the module is an optional dependency (ADR 0023), so a module that offers leads works without it. More operations (signals, profiles,
/// activities, the timeline) follow with the steps of the plan that build them.
/// </summary>
public interface ICrm
{
    /// <summary>Creates a lead with the same rules as the HTTP operation and returns its id. An e-mail address that an open lead has already is refused (PRD L4).</summary>
    Task<Guid> CreateLeadAsync(NewLead lead, CancellationToken cancellationToken);
}
