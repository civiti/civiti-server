using Civiti.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Civiti.Infrastructure.Data.Configurations;

public class AdminActionOriginConfiguration : IEntityTypeConfiguration<AdminActionOrigin>
{
    public void Configure(EntityTypeBuilder<AdminActionOrigin> builder)
    {
        builder.HasKey(o => o.AdminActionId);

        builder.Property(o => o.Source).IsRequired().HasMaxLength(20);
        builder.Property(o => o.ClientId).HasMaxLength(200);

        builder.HasOne<AdminAction>()
            .WithOne()
            .HasForeignKey<AdminActionOrigin>(o => o.AdminActionId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
