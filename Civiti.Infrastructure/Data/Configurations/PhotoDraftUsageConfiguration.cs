using Civiti.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Civiti.Infrastructure.Data.Configurations;

public class PhotoDraftUsageConfiguration : IEntityTypeConfiguration<PhotoDraftUsage>
{
    public void Configure(EntityTypeBuilder<PhotoDraftUsage> builder)
    {
        // PhotoDraftUsageStore writes to this table with raw SQL, so its name is fixed here.
        builder.ToTable("PhotoDraftUsage");

        builder.HasKey(u => u.UserProfileId);

        builder.HasOne<UserProfile>()
            .WithMany()
            .HasForeignKey(u => u.UserProfileId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
