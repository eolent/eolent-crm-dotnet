using System;
using Eolent.Crm.Domain;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Crm.Infrastructure;

/// <summary>The tables of the module. The application's migrations create them from the combined model (modules ship no migrations).</summary>
public sealed class CrmModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<Lead>(e =>
        {
            e.ToTable("crm_leads");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Name).HasMaxLength(200);
            e.Property(static x => x.Email).HasMaxLength(320);
            e.Property(static x => x.EmailKey).HasMaxLength(320);
            e.Property(static x => x.OpenMarker).HasMaxLength(320).IsRequired();
            e.Property(static x => x.SearchKey).HasMaxLength(800);
            e.Property(static x => x.Phone).HasMaxLength(50);
            e.Property(static x => x.Company).HasMaxLength(200);
            e.Property(static x => x.Country).HasMaxLength(2);
            e.Property(static x => x.Language).HasMaxLength(35);
            e.Property(static x => x.Source).HasMaxLength(50).IsRequired();
            e.Property(static x => x.Note).HasMaxLength(2000);
            e.Property(static x => x.Status).HasMaxLength(20).IsRequired();
            e.Property(static x => x.DisqualifyReason).HasMaxLength(50);
            // One open lead per address (PRD L4, X4): a unique index on the marker, which is the address while the lead is open and a value of its own otherwise (see Lead.OpenMarker).
            e.HasIndex(static x => new { x.TenantId, x.OpenMarker }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.Status, x.CreatedAt });
            e.HasIndex(static x => new { x.TenantId, x.OwnerId, x.CreatedAt });
            e.HasIndex(static x => new { x.TenantId, x.EmailKey });
        });
        modelBuilder.Entity<LeadStatusChange>(e =>
        {
            e.ToTable("crm_lead_status_changes");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.FromStatus).HasMaxLength(20);
            e.Property(static x => x.ToStatus).HasMaxLength(20).IsRequired();
            e.Property(static x => x.Reason).HasMaxLength(50);
            e.HasIndex(static x => new { x.TenantId, x.LeadId, x.At });
        });
        modelBuilder.Entity<OptionValue>(e =>
        {
            e.ToTable("crm_options");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Kind).HasMaxLength(30).IsRequired();
            e.Property(static x => x.Code).HasMaxLength(50).IsRequired();
            e.Property(static x => x.Names).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.Kind, x.Code }).IsUnique();
        });
        modelBuilder.Entity<Pipeline>(e =>
        {
            e.ToTable("crm_pipelines");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Name).HasMaxLength(100).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.Name }).IsUnique();
        });
        modelBuilder.Entity<PipelineStage>(e =>
        {
            e.ToTable("crm_pipeline_stages");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(static x => x.Kind).HasMaxLength(10).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.PipelineId, x.SortOrder }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.PipelineId, x.Name }).IsUnique();
        });
        modelBuilder.Entity<Opportunity>(e =>
        {
            e.ToTable("crm_opportunities");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(static x => x.SearchKey).HasMaxLength(200);
            e.Property(static x => x.Value).HasPrecision(19, 4);
            e.Property(static x => x.Currency).HasMaxLength(3);
            e.Property(static x => x.Source).HasMaxLength(50).IsRequired();
            e.Property(static x => x.LostReason).HasMaxLength(50);
            e.HasIndex(static x => new { x.TenantId, x.PipelineId, x.StageId });
            e.HasIndex(static x => new { x.TenantId, x.OwnerId, x.ClosedAt });
            e.HasIndex(static x => new { x.TenantId, x.CompanyId });
            e.HasIndex(static x => new { x.TenantId, x.PersonId });
            e.HasIndex(static x => new { x.TenantId, x.CreatedAt });
        });
        modelBuilder.Entity<OpportunityContact>(e =>
        {
            e.ToTable("crm_opportunity_contacts");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Role).HasMaxLength(100);
            e.HasIndex(static x => new { x.TenantId, x.OpportunityId, x.PersonId }).IsUnique();
        });
        modelBuilder.Entity<OpportunityDocument>(e =>
        {
            e.ToTable("crm_opportunity_documents");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Module).HasMaxLength(100).IsRequired();
            e.Property(static x => x.EntityType).HasMaxLength(100).IsRequired();
            e.Property(static x => x.EntityId).HasMaxLength(128).IsRequired();
            e.Property(static x => x.Title).HasMaxLength(200).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.OpportunityId });
        });
        modelBuilder.Entity<OpportunityStageChange>(e =>
        {
            e.ToTable("crm_opportunity_stage_changes");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.LostReason).HasMaxLength(50);
            e.Property(static x => x.Value).HasPrecision(19, 4);
            e.Property(static x => x.Currency).HasMaxLength(3);
            e.HasIndex(static x => new { x.TenantId, x.OpportunityId, x.ChangedAt });
            e.HasIndex(static x => new { x.TenantId, x.ToStageId, x.ChangedAt });
        });
        modelBuilder.Entity<ConsentRecord>(e =>
        {
            e.ToTable("crm_consent_records");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.AddressKey).HasMaxLength(320).IsRequired();
            e.Property(static x => x.Purpose).HasMaxLength(50).IsRequired();
            e.Property(static x => x.Basis).HasMaxLength(20).IsRequired();
            e.Property(static x => x.Source).HasMaxLength(100);
            e.HasIndex(static x => new { x.TenantId, x.AddressKey, x.Purpose });
        });
        modelBuilder.Entity<Suppression>(e =>
        {
            e.ToTable("crm_suppressions");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.AddressKey).HasMaxLength(320).IsRequired();
            e.Property(static x => x.Reason).HasMaxLength(20).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.AddressKey }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.AddedAt });
        });
        modelBuilder.Entity<Rule>(e =>
        {
            e.ToTable("crm_rules");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Kind).HasMaxLength(10).IsRequired();
            e.Property(static x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(static x => x.Condition).HasMaxLength(2000).IsRequired();
            e.Property(static x => x.Action).HasMaxLength(2000).IsRequired();
            e.Property(static x => x.DisabledReason).HasMaxLength(200);
            e.HasIndex(static x => new { x.TenantId, x.Name }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.Enabled, x.SortOrder });
        });
        modelBuilder.Entity<ScoreEntry>(e =>
        {
            e.ToTable("crm_score_entries");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.TargetKey).HasMaxLength(60).IsRequired();
            e.Property(static x => x.TriggerKey).HasMaxLength(150).IsRequired();
            // A rule adds its points once per trigger and target (PRD RL2, X4).
            e.HasIndex(static x => new { x.TenantId, x.RuleId, x.TriggerKey, x.TargetKey }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.TargetKey, x.ExpiresAt });
        });
        modelBuilder.Entity<NurtureStep>(e =>
        {
            e.ToTable("crm_nurture_steps");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.TargetKey).HasMaxLength(60).IsRequired();
            e.Property(static x => x.TriggerKey).HasMaxLength(150).IsRequired();
            e.Property(static x => x.State).HasMaxLength(10).IsRequired();
            e.Property(static x => x.Reason).HasMaxLength(30);
            e.HasIndex(static x => new { x.TenantId, x.RuleId, x.TargetKey }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.State, x.DueAt });
        });
        modelBuilder.Entity<RuleFiring>(e =>
        {
            e.ToTable("crm_rule_firings");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.TriggerKey).HasMaxLength(150).IsRequired();
            e.Property(static x => x.TargetKey).HasMaxLength(60).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.RuleId, x.TriggerKey, x.TargetKey }).IsUnique();
        });
        modelBuilder.Entity<AssignmentTurn>(e =>
        {
            e.ToTable("crm_assignment_turns");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.PoolKey).HasMaxLength(150).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.PoolKey, x.UserId }).IsUnique();
        });
        modelBuilder.Entity<CrmProfile>(e =>
        {
            e.ToTable("crm_profiles");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.PartyKind).HasMaxLength(10).IsRequired();
            e.Property(static x => x.LifecycleStage).HasMaxLength(50);
            e.HasIndex(static x => new { x.TenantId, x.PartyKind, x.PartyId }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.LifecycleStage });
            e.HasIndex(static x => new { x.TenantId, x.OwnerId });
        });
        modelBuilder.Entity<StageChange>(e =>
        {
            e.ToTable("crm_stage_changes");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.FromStage).HasMaxLength(50);
            e.Property(static x => x.ToStage).HasMaxLength(50).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.ProfileId, x.ChangedAt });
            e.HasIndex(static x => new { x.TenantId, x.ToStage, x.ChangedAt });
        });
        modelBuilder.Entity<Tag>(e =>
        {
            e.ToTable("crm_tags");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.RecordKind).HasMaxLength(12).IsRequired();
            // 50 characters (code points) can take up to 200 UTF-16 units once spelled out.
            e.Property(static x => x.Label).HasMaxLength(200).IsRequired();
            e.Property(static x => x.LabelKey).HasMaxLength(200).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.RecordKind, x.RecordId, x.LabelKey }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.LabelKey });
        });
        modelBuilder.Entity<Signal>(e =>
        {
            e.ToTable("crm_signals");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Kind).HasMaxLength(50).IsRequired();
            e.Property(static x => x.ExternalId).HasMaxLength(100).IsRequired();
            e.Property(static x => x.Data).HasMaxLength(4096);
            // A signal is recorded once (PRD S1, X2).
            e.HasIndex(static x => new { x.TenantId, x.Kind, x.ExternalId }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.LeadId, x.OccurredAt });
            e.HasIndex(static x => new { x.TenantId, x.PersonId, x.OccurredAt });
            e.HasIndex(static x => new { x.TenantId, x.CompanyId, x.OccurredAt });
            e.HasIndex(static x => new { x.TenantId, x.Kind, x.OccurredAt });
        });
        modelBuilder.Entity<Activity>(e =>
        {
            e.ToTable("crm_activities");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Kind).HasMaxLength(10).IsRequired();
            e.Property(static x => x.Subject).HasMaxLength(255).IsRequired();
            e.Property(static x => x.SearchKey).HasMaxLength(255);
            e.Property(static x => x.Body).HasMaxLength(10_000);
            e.Property(static x => x.Location).HasMaxLength(255);
            e.Property(static x => x.SourceModule).HasMaxLength(40);
            e.Property(static x => x.SourceKind).HasMaxLength(100);
            e.Property(static x => x.SourceKey).HasMaxLength(400);
            e.Property(static x => x.Link).HasMaxLength(500);
            // A repeat of a module's entry (module, record, event) is the same entry: unique where the key is set (the SQL Server provider filters out the nulls of a unique index on its own; PostgreSQL treats nulls as distinct).
            e.HasIndex(static x => new { x.TenantId, x.SourceKey }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.OwnerId, x.DoneAt, x.DueAt });
            e.HasIndex(static x => new { x.TenantId, x.At });
            e.HasIndex(static x => new { x.TenantId, x.Kind, x.DoneAt, x.ReminderSentAt });
        });
        modelBuilder.Entity<ActivityLink>(e =>
        {
            e.ToTable("crm_activity_links");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.RecordKind).HasMaxLength(20).IsRequired();
            e.Property(static x => x.Module).HasMaxLength(100);
            e.Property(static x => x.EntityType).HasMaxLength(100);
            e.Property(static x => x.EntityId).HasMaxLength(128);
            e.Property(static x => x.RecordKey).HasMaxLength(400).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.ActivityId, x.RecordKey }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.RecordKey });
        });
        modelBuilder.Entity<ActivityAttendee>(e =>
        {
            e.ToTable("crm_activity_attendees");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.AttendeeKind).HasMaxLength(10).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.ActivityId, x.AttendeeKind, x.AttendeeId }).IsUnique();
        });
        modelBuilder.Entity<EmailTemplate>(e =>
        {
            e.ToTable("crm_email_templates");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(static x => x.Language).HasMaxLength(10).IsRequired();
            e.Property(static x => x.Subject).HasMaxLength(255).IsRequired();
            e.Property(static x => x.Body).HasMaxLength(20_000).IsRequired();
            e.Property(static x => x.Purpose).HasMaxLength(50);
            e.Property(static x => x.NameKey).HasMaxLength(100).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.NameKey, x.Language }).IsUnique();
        });
        modelBuilder.Entity<EmailThread>(e =>
        {
            e.ToTable("crm_email_threads");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.ThreadKey).HasMaxLength(255).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.ThreadKey }).IsUnique();
        });
        modelBuilder.Entity<EmailMessage>(e =>
        {
            e.ToTable("crm_email_messages");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.MessageId).HasMaxLength(255).IsRequired();
            e.Property(static x => x.Direction).HasMaxLength(10).IsRequired();
            e.Property(static x => x.ReviewState).HasMaxLength(10);
            e.HasIndex(static x => new { x.TenantId, x.ReviewState, x.SentAt });
            e.Property(static x => x.Subject).HasMaxLength(500);
            e.HasIndex(static x => new { x.TenantId, x.MessageId }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.ThreadId, x.SentAt });
            e.HasIndex(static x => new { x.TenantId, x.MailboxId });
        });
        modelBuilder.Entity<Mailbox>(e =>
        {
            e.ToTable("crm_mailboxes");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(static x => x.Host).HasMaxLength(255).IsRequired();
            e.Property(static x => x.UserName).HasMaxLength(255).IsRequired();
            e.Property(static x => x.ProtectedPassword).HasMaxLength(2000).IsRequired();
            e.Property(static x => x.Status).HasMaxLength(10).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.Status });
        });
        modelBuilder.Entity<MailboxFolder>(e =>
        {
            e.ToTable("crm_mailbox_folders");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Name).HasMaxLength(255).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.MailboxId, x.Name }).IsUnique();
        });
        modelBuilder.Entity<EmailParticipant>(e =>
        {
            e.ToTable("crm_email_participants");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Role).HasMaxLength(5).IsRequired();
            e.Property(static x => x.Address).HasMaxLength(320).IsRequired();
            e.Property(static x => x.AddressKey).HasMaxLength(320).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.AddressKey });
            e.HasIndex(static x => new { x.TenantId, x.MessageId });
            e.HasIndex(static x => new { x.TenantId, x.PersonId });
            e.HasIndex(static x => new { x.TenantId, x.LeadId });
        });
    }
}
