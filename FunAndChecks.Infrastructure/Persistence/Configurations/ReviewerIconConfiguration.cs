using FunAndChecks.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FunAndChecks.Infrastructure.Persistence.Configurations;

public sealed class ReviewerIconConfiguration : IEntityTypeConfiguration<ReviewerIcon>
{
    private const int CONTENT_TYPE_MAX_LENGTH = 64;

    public void Configure(EntityTypeBuilder<ReviewerIcon> builder)
    {
        builder.ToTable("ReviewerIcons");
        builder.HasKey(icon => icon.AdminId);
        builder.HasIndex(icon => icon.Id).IsUnique();
        builder.Property(icon => icon.ContentType).HasMaxLength(CONTENT_TYPE_MAX_LENGTH);
        builder.HasOne<Admin>().WithOne().HasForeignKey<ReviewerIcon>(icon => icon.AdminId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
