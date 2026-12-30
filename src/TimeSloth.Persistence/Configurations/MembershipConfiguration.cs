using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TimeSloth.Domain.Access;
using TimeSloth.Domain.Resources;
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
        // A concurrency token too: a mail leaving for an address while the Owner corrects
        // it must not leave behind a link that is valid for the new one (ADR-0042).
        builder.Property(m => m.Email).HasColumnType("citext").IsRequired().IsConcurrencyToken();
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

        // SHA-256, in hexadecimal.
        builder.Property(m => m.InviteTokenHash).HasMaxLength(64);
        builder.HasIndex(m => m.InviteTokenHash)
            .IsUnique()
            .HasFilter("invite_token_hash IS NOT NULL")
            .HasDatabaseName("ux_memberships_invite_token_hash");

        // A person who is deleted takes the link with them, not the user (ADR-0042).
        builder.HasOne<Resource>()
            .WithMany()
            .HasForeignKey(m => m.ResourceId)
            .OnDelete(DeleteBehavior.SetNull);
        builder.HasIndex(m => m.ResourceId)
            .IsUnique()
            .HasFilter("resource_id IS NOT NULL")
            .HasDatabaseName("ux_memberships_resource_id");

        builder.Ignore(m => m.IsPending);
    }
}
