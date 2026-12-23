namespace Eolent.Crm.Contracts;

/// <summary>The codes of the errors of the module (declared in <c>module.json</c> and the i18n files), so that a module that uses only this package can tell them apart.</summary>
public static class CrmErrors
{
    /// <summary>An open lead has this address (PRD L4): 409, names the existing lead.</summary>
    public const string LeadDuplicate = "Crm.Leads.Duplicate";

    /// <summary>The lead cannot move to the status (PRD L2): 422.</summary>
    public const string LeadStatusInvalid = "Crm.Leads.StatusInvalid";

    /// <summary>Another rule has this name (PRD RL1): 409.</summary>
    public const string RuleNameTaken = "Crm.Rules.NameTaken";

    /// <summary>An address in a signal matches no lead or person and the tenant does not create leads for unknown addresses (PRD S1): 422.</summary>
    public const string SignalUnknownSubject = "Crm.Signals.UnknownSubject";

    /// <summary>The lead is final (converted or merged) and never changes (PRD L2): 409.</summary>
    public const string LeadFinal = "Crm.Leads.Final";

    /// <summary>An option value of a list is unknown or inactive: 422.</summary>
    public const string OptionUnknown = "Crm.Options.Unknown";

    /// <summary>An option code is already taken in its list (OL1): 409.</summary>
    public const string OptionCodeTaken = "Crm.Options.CodeTaken";

    /// <summary>Someone else changed the same data at the same moment (X4): 409, repeat the request.</summary>
    public const string Conflict = "Crm.Request.Conflict";

    /// <summary>A party of an opportunity is not an active record of Parties (PRD O2, Parties K4): 400.</summary>
    public const string PartyInvalid = "Crm.Opportunities.PartyInvalid";

    /// <summary>The stage is not an open stage of the opportunity's pipeline (PRD O2): 422.</summary>
    public const string StageInvalid = "Crm.Opportunities.StageInvalid";

    /// <summary>Leaving a won or lost stage needs the permission to reopen (PRD O3): 403.</summary>
    public const string ReopenForbidden = "Crm.Opportunities.ReopenForbidden";

    /// <summary>A closed opportunity's probability does not change (PRD O2): 409.</summary>
    public const string OpportunityClosed = "Crm.Opportunities.Closed";

    /// <summary>The pipeline name is taken (PRD O1): 409.</summary>
    public const string PipelineNameTaken = "Crm.Pipelines.NameTaken";

    /// <summary>A pipeline must keep a stage of each kind (PRD O1): 422.</summary>
    public const string PipelineKinds = "Crm.Pipelines.Kinds";

    /// <summary>The stage name is taken within the pipeline: 409.</summary>
    public const string StageNameTaken = "Crm.Stages.NameTaken";

    /// <summary>The stage has opportunities, so its kind cannot change (PRD O4): 409.</summary>
    public const string StageInUse = "Crm.Stages.InUse";

    /// <summary>Only a task can be marked done (PRD A3): 422.</summary>
    public const string NotATask = "Crm.Activities.NotATask";

    /// <summary>A logged e-mail is not changed or deleted by hand (PRD A6): 409.</summary>
    public const string EmailLocked = "Crm.Activities.EmailLocked";

    /// <summary>A timeline entry another module wrote is changed only by that module, and goes with its contact (PRD K1, M4): 409.</summary>
    public const string ModuleEntryLocked = "Crm.Activities.ModuleEntryLocked";

    /// <summary>Deleting this activity needs the permission, or being the owner of a task or note (PRD A6): 403.</summary>
    public const string DeleteForbidden = "Crm.Activities.DeleteForbidden";

    /// <summary>A record an activity is linked to does not exist (PRD A2): 400.</summary>
    public const string RecordInvalid = "Crm.Activities.RecordInvalid";

    /// <summary>The template name is taken in its language (PRD E2): 409.</summary>
    public const string TemplateNameTaken = "Crm.Email.TemplateNameTaken";

    /// <summary>A merge field is not one of the fixed set, or has no value for the recipient (PRD E2): 400.</summary>
    public const string FieldInvalid = "Crm.Email.FieldInvalid";

    /// <summary>A recipient has no e-mail address (PRD E1): 400.</summary>
    public const string RecipientNoAddress = "Crm.Email.RecipientNoAddress";

    /// <summary>The mail module is not installed, so nothing can be sent (PRD E1): 409.</summary>
    public const string MailUnavailable = "Crm.Email.Unavailable";

    /// <summary>The message is not waiting for review (PRD E3): 409.</summary>
    public const string NotPending = "Crm.Email.NotPending";

    /// <summary>The owner is not an active user (PRD L6): 422.</summary>
    public const string OwnerInvalid = "Crm.Owner.Invalid";

    /// <summary>A record has the most tags it may have (PRD P4).</summary>
    public const string TagLimit = "Crm.Tags.Limit";

    /// <summary>The party was erased (PRD D2): its profile and tags are not written again.</summary>
    public const string ProfileErased = "Crm.Profiles.Erased";

    /// <summary>A lead was erased on a data-protection request and cannot be merged (422).</summary>
    public const string LeadErased = "Crm.Leads.Erased";

    /// <summary>The contact (a lead or a person) was erased on a data-protection request, or the address belongs to one that was and is kept only as a keyed hash (422).</summary>
    public const string ContactErased = "Crm.Contacts.Erased";
}
