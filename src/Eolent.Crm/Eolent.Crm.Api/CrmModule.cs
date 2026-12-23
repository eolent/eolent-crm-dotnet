using System;
using Eolent.Crm.Application;
using Eolent.Crm.Contracts;
using Eolent.Crm.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Http;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Crm.Api;

/// <summary>
/// The CRM module: leads, the lifecycle of people and companies, opportunities and activities (the steps of the plan add them one by one). Add it with <c>builder.AddModule(new CrmModule())</c> after the
/// identity, parties, settings and jobs modules (and the mail module, which is optional: without it no e-mail is sent); it registers its own model (<c>IModuleModel</c>). Map the operations with
/// <c>endpoints.MapEolentCrm()</c> and call <c>AddEolentListQueries()</c> for their cursors.
/// </summary>
public sealed class CrmModule : EolentModule
{
    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, CrmModel>());
        services.TryAddScoped<IOptionStore, EfOptionStore>();
        services.TryAddScoped<OptionService>();
        services.TryAddScoped<ILeadStore, EfLeadStore>();
        services.TryAddScoped<LeadService>();
        services.TryAddScoped<ContactDirectory>();
        services.TryAddScoped<LeadConversionService>();
        services.TryAddScoped<LeadMergeService>();
        services.TryAddScoped<IReportStore, EfReportStore>();
        services.TryAddScoped<ReportService>();
        services.TryAddScoped<LeadImportService>();
        services.TryAddScoped<IErasureStore, EfErasureStore>();
        services.TryAddScoped<IProfileStore, EfProfileStore>();
        services.TryAddScoped<ProfileService>();
        services.TryAddScoped<TagService>();
        services.TryAddScoped<SuppressionHasher>();
        services.TryAddScoped<ErasureService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Eolent.Kernel.Outbox.IEventSubscriber, PartyErasedSubscriber>());
        services.TryAddScoped<IConsentStore, EfConsentStore>();
        services.TryAddScoped<ConsentService>();
        services.AddDataProtection();
        services.TryAddSingleton<UnsubscribeTokens>();
        services.TryAddSingleton<IUnsubscribeLinks>(static sp => sp.GetRequiredService<UnsubscribeTokens>());
        services.TryAddScoped<NurtureService>();
        services.TryAddScoped<CaptureService>();
        services.AddEolentJob<NurtureJob>(NurtureJob.Name);
        services.TryAddScoped<IRuleStore, EfRuleStore>();
        services.TryAddScoped<ILeadScorer, RuleScorer>();
        services.TryAddScoped<RuleService>();
        services.TryAddScoped<RoundRobin>();
        services.TryAddScoped<RuleEngine>();
        services.TryAddScoped<ScoreService>();
        services.AddEolentJob<ScoreExpiryJob>(ScoreExpiryJob.Name);
        services.TryAddScoped<ISignalStore, EfSignalStore>();
        services.TryAddScoped<SignalService>();
        services.TryAddScoped<IPipelineStore, EfPipelineStore>();
        services.TryAddScoped<PipelineService>();
        services.TryAddScoped<IOpportunityStore, EfOpportunityStore>();
        services.TryAddScoped<OpportunityService>();
        services.TryAddScoped<IActivityStore, EfActivityStore>();
        services.TryAddScoped<ActivityService>();
        services.TryAddScoped<ActivityReminders>();
        services.TryAddScoped<IActivityReminders>(static provider => provider.GetRequiredService<ActivityReminders>());
        services.TryAddScoped<IEmailStore, EfEmailStore>();
        services.TryAddScoped<EmailService>();
        services.TryAddScoped<CrmInboundMailHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Eolent.Kernel.Mail.IInboundMailHandler, CrmInboundMailHandler>());
        services.TryAddScoped<MailReviewService>();

        // The body of a logged message is a file of the message in the files module (PRD E5); bodies logged before that are moved by a job.
        services.TryAddScoped<MailBodies>();
        services.TryAddScoped<MailBodyMoveService>();
        services.AddEolentJob<MailBodyMoveJob>(MailBodyMoveJob.Name);
        services.AddEolentJob<MailRetentionJob>(MailRetentionJob.Name);

        // Mailboxes (PRD E4, D3): the password of a mailbox is a secret of its record (ADR 0026), so a Production host keeps its key ring; the IMAP server's address goes through the outgoing-address check.
        services.AddEolentSecretColumn(MailboxSecrets.Password);
        services.AddEolentOutgoingClient(ImapMailboxReader.ClientName);
        services.TryAddScoped<IMailboxStore, EfMailboxStore>();
        services.TryAddScoped<IMailboxReader, ImapMailboxReader>();
        services.TryAddScoped<MailboxService>();
        services.TryAddScoped<MailboxPollService>();
        services.AddEolentJob<MailboxPollJob>(MailboxPollJob.Name);
        services.AddEolentJob<RemindersJob>(RemindersJob.Name);

        // Other modules use this one only through its Contracts project (ADR 0009).
        services.TryAddScoped<ICrm, CrmFacade>();
    }
}
