using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Contracts;
using Eolent.Kernel.Errors;

namespace Eolent.Crm.Application;

/// <summary>The names of the settings of lead capture (PRD L3).</summary>
public static class CrmCaptureSettings
{
    /// <summary>The secret that verifies the calls of a website or form tool to the capture endpoint (ADR 0021).</summary>
    public const string Secret = "Crm.Capture.Secret";
}

/// <summary>What capture answers: the lead and whether this call made it.</summary>
/// <param name="LeadId">The lead.</param>
/// <param name="Created">True when this call created it; false when an open lead with the address already existed and got a note.</param>
public sealed record CaptureResult(Guid LeadId, bool Created);

/// <summary>Capture of a lead from a website, form tool or the customer's product (PRD L3): the fields of L1, a source and optionally a consent record (C1). A second capture with the address of an open lead creates nothing: it adds a note to the first.</summary>
public sealed class CaptureService(LeadService leads, ILeadStore leadStore, ActivityService activities, ConsentService consent)
{
    private static readonly string[] Known = ["name", "email", "phone", "companyName", "country", "language", "source", "note", "consent"];

    /// <summary>Reads the payload and creates the lead or notes the repeat.</summary>
    public async Task<CaptureResult> CaptureAsync(JsonElement body, CancellationToken cancellationToken)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/")]);
        }

        foreach (var property in body.EnumerateObject())
        {
            if (Array.IndexOf(Known, property.Name) < 0)
            {
                throw new EolentValidationException([ValidationItem.Invalid("/" + property.Name)]);
            }
        }

        var request = new NewLead(Text(body, "name"), Text(body, "email"), Text(body, "phone"), Text(body, "companyName"), Text(body, "country"), Text(body, "language"), Text(body, "source"), Text(body, "note"));
        string? purpose = null;
        string? basis = null;
        if (body.TryGetProperty("consent", out var given))
        {
            purpose = given.ValueKind == JsonValueKind.Object ? Text(given, "purpose") : null;
            basis = given.ValueKind == JsonValueKind.Object ? Text(given, "basis") : null;
            if (purpose is null || string.IsNullOrWhiteSpace(request.Email))
            {
                throw new EolentValidationException([ValidationItem.Invalid("/consent")]);
            }

            // A bad consent is refused before the lead is written, so a failed call leaves nothing behind.
            ConsentService.Validate(new NewConsent(request.Email, purpose, basis, null, "capture"));
        }

        // The lead's own fields are checked before anything is written, so a 400 for a field leaves no consent behind.
        await leads.ValidateAsync(request, cancellationToken).ConfigureAwait(false);

        // The consent is written first: whenever a lead or note exists the consent does too, and a retry of a failed call
        // finds it in force and does not add a second one. Consent belongs to the address, not to the lead.
        // What can still fail after it is the create itself (a race or the database), not the fields; the consent stays then, which is right, as the person gave it.
        if (purpose is not null)
        {
            var inForce = (await consent.ListAsync(request.Email, cancellationToken).ConfigureAwait(false)).Any(r => r.Purpose == purpose && r.WithdrawnAt is null);
            if (!inForce)
            {
                await consent.RecordAsync(new NewConsent(request.Email, purpose, basis, null, "capture"), cancellationToken).ConfigureAwait(false);
            }
        }

        Guid leadId;
        var created = true;
        try
        {
            leadId = (await leads.CreateAsync(request, cancellationToken).ConfigureAwait(false)).Id;
        }
        catch (EolentException ex) when (ex.Code == CrmErrors.LeadDuplicate && ex.Arguments.TryGetValue("existingId", out var existing) && existing is Guid existingId && existingId != Guid.Empty)
        {
            leadId = existingId;
            created = false;
            // A note needs an owner: the lead's, else the user who made the lead; a lead with neither gets no note.
            var lead = await leadStore.GetAsync(leadId, cancellationToken).ConfigureAwait(false);
            if ((lead?.OwnerId ?? lead?.CreatedBy) is { } owner)
            {
                await activities.CreateAsync(new NewActivity("note", "Submitted again", request.Note, OwnerId: owner, Links: [new LinkInput(Eolent.Crm.Domain.RecordKinds.Lead, leadId)]), cancellationToken).ConfigureAwait(false);
            }
        }

        return new CaptureResult(leadId, created);
    }

    private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
