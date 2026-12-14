using Civiti.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Civiti.Infrastructure.Data.Configurations;

public class McpAdminAccessConfiguration : IEntityTypeConfiguration<McpAdminAccess>
{
    public void Configure(EntityTypeBuilder<McpAdminAccess> builder)
    {
        builder.ToTable("McpAdminAccess");

        builder.HasKey(a => a.UserProfileId);

        builder.Property(a => a.UpdatedAt)
            .IsRequired();

        builder.HasOne<UserProfile>()
            .WithMany()
            .HasForeignKey(a => a.UserProfileId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
