using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TimeSloth.Domain.Access;
using TimeSloth.Persistence.Tenancy;

namespace TimeSloth.Persistence.Configurations;

public sealed class MembershipConfiguration : IEntityTypeConfiguration<Membership>
{
    public void Configure(EntityTypeBuilder<Membership> builder)
    {
        builder.ToTable("memberships");
        builder.HasKey(m => m.Id);
        builder.HasTenantId();

        // citext, like Resource.Email: one unique index then covers
        // "user@x" vs "User@X" without normalizing in the domain.
        builder.Property(m => m.Email).HasColumnType("citext").IsRequired();
        builder.Property(m => m.UserSub).HasMaxLength(256);
        builder.Property(m => m.DisplayName).HasMaxLength(200);
        builder.Property(m => m.GrantedByUserSub).HasMaxLength(256);
        builder.Property(m => m.Role).HasConversion<string>().HasMaxLength(20).IsRequired();

        // Both across ALL tenants, unlike every other natural key: one person belongs
        // to one tenant (ADR-0040), and finding the tenant from the person relies on
        // there being at most one row. Unique indexes hold regardless of RLS.
        builder.HasIndex(m => m.Email)
            .IsUnique()
            .HasDatabaseName("ux_memberships_email");

        // Filtered so that many pending invites (user_sub NULL) coexist.
        builder.HasIndex(m => m.UserSub)
            .IsUnique()
            .HasFilter("user_sub IS NOT NULL")
            .HasDatabaseName("ux_memberships_user_sub");

        builder.Ignore(m => m.IsPending);
    }
}
