using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TimeSloth.Domain.Tenancy;

namespace TimeSloth.Persistence.ControlPlane.Configurations;

public sealed class TenantConfiguration : IEntityTypeConfiguration<Tenant>
{
    public void Configure(EntityTypeBuilder<Tenant> builder)
    {
        builder.ToTable("tenants", t => t.HasCheckConstraint("ck_tenants_max_members", "max_members >= 1"));
        builder.HasKey(t => t.Id);

        // citext, like every natural key here: an operator who types "Acme" finds acme.
        // It also keeps this context declaring the extension. Without a citext column
        // EF would emit DROP EXTENSION citext, which the domain schema depends on.
        builder.Property(t => t.Code).HasColumnType("citext").IsRequired();

        builder.Property(t => t.Name).HasMaxLength(500).IsRequired();
        builder.Property(t => t.Status)
            .HasConversion<string>()
            .HasMaxLength(20)
            .IsRequired();

        // Also what the tenants that exist get when the column arrives.
        builder.Property(t => t.MaxMembers).HasDefaultValue(Tenant.DefaultMaxMembers).IsRequired();

        builder.Property(t => t.CreatedAt).IsRequired();

        builder.HasIndex(t => t.Code)
            .IsUnique()
            .HasDatabaseName("ux_tenants_code");
    }
}
