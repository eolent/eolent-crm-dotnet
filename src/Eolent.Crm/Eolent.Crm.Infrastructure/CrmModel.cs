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
            e.Property(static x => x.OpenMarker).HasMaxLength(320);
            e.Property(static x => x.SearchKey).HasMaxLength(800);
            e.Property(static x => x.Phone).HasMaxLength(50);
            e.Property(static x => x.Company).HasMaxLength(200);
            e.Property(static x => x.Country).HasMaxLength(2);
            e.Property(static x => x.Language).HasMaxLength(35);
            e.Property(static x => x.Source).HasMaxLength(50).IsRequired();
            e.Property(static x => x.Note).HasMaxLength(2000);
            e.Property(static x => x.Status).HasMaxLength(20).IsRequired();
            e.Property(static x => x.DisqualifyReason).HasMaxLength(50);
            // One open lead per address (PRD L4, X4): a unique index on the marker, which is null for a lead that is not open (a unique index allows many nulls: the filter is explicit for SQL Server).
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
    }
}
