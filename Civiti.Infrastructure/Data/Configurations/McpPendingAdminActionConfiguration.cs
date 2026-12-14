using Civiti.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Civiti.Infrastructure.Data.Configurations;

public class McpPendingAdminActionConfiguration : IEntityTypeConfiguration<McpPendingAdminAction>
{
    public void Configure(EntityTypeBuilder<McpPendingAdminAction> builder)
    {
        builder.HasKey(a => a.Id);

        builder.Property(a => a.AdminSupabaseUserId).IsRequired().HasMaxLength(255);
        builder.Property(a => a.ClientId).HasMaxLength(200);
        builder.Property(a => a.Reason).HasMaxLength(2000);
        builder.Property(a => a.Notes).HasMaxLength(2000);
        builder.Property(a => a.Outcome).HasMaxLength(50);
        builder.Property(a => a.OutcomeMessage).HasMaxLength(500);

        // Housekeeping deletes an admin's old proposals by age.
        builder.HasIndex(a => new { a.AdminUserProfileId, a.CreatedAt });

        builder.HasOne<UserProfile>()
            .WithMany()
            .HasForeignKey(a => a.AdminUserProfileId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<Issue>()
            .WithMany()
            .HasForeignKey(a => a.IssueId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
