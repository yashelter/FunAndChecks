using FunAndChecks.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FunAndChecks.Infrastructure.Persistence.Configurations;

public class SlotPoolConfiguration : IEntityTypeConfiguration<SlotPool>
{
    public void Configure(EntityTypeBuilder<SlotPool> builder)
    {
        builder.Property(p => p.Name).HasMaxLength(200);
        builder.Property(p => p.Description).HasMaxLength(1000);
        builder.HasIndex(p => p.SubjectId);
        builder.HasOne(p => p.Subject)
            .WithMany()
            .HasForeignKey(p => p.SubjectId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class SlotPoolMemberConfiguration : IEntityTypeConfiguration<SlotPoolMember>
{
    public void Configure(EntityTypeBuilder<SlotPoolMember> builder)
    {
        builder.Property(m => m.Note).HasMaxLength(300);
        builder.HasIndex(m => new { m.SlotPoolId, m.StudentId }).IsUnique();
        builder.HasIndex(m => m.StudentId);

        builder.HasOne(m => m.SlotPool)
            .WithMany(p => p.Members)
            .HasForeignKey(m => m.SlotPoolId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(m => m.Student)
            .WithMany()
            .HasForeignKey(m => m.StudentId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(m => m.AddedByAdmin)
            .WithMany()
            .HasForeignKey(m => m.AddedByAdminId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}

public class SlotPoolRequiredTaskConfiguration : IEntityTypeConfiguration<SlotPoolRequiredTask>
{
    public void Configure(EntityTypeBuilder<SlotPoolRequiredTask> builder)
    {
        builder.HasKey(rt => new { rt.SlotPoolId, rt.TaskId });

        builder.HasOne(rt => rt.SlotPool)
            .WithMany(p => p.RequiredTasks)
            .HasForeignKey(rt => rt.SlotPoolId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(rt => rt.Task)
            .WithMany()
            .HasForeignKey(rt => rt.TaskId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class SlotSessionConfiguration : IEntityTypeConfiguration<SlotSession>
{
    public void Configure(EntityTypeBuilder<SlotSession> builder)
    {
        builder.Property(s => s.Name).HasMaxLength(200);
        builder.Property(s => s.Location).HasMaxLength(200);
        builder.HasIndex(s => new { s.SlotPoolId, s.StartsAtUtc });

        builder.HasOne(s => s.SlotPool)
            .WithMany(p => p.Sessions)
            .HasForeignKey(s => s.SlotPoolId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class TimeSlotConfiguration : IEntityTypeConfiguration<TimeSlot>
{
    public void Configure(EntityTypeBuilder<TimeSlot> builder)
    {
        builder.Property(t => t.Label).HasMaxLength(100);
        builder.HasIndex(t => new { t.SlotSessionId, t.StartsAtUtc });

        builder.HasOne(t => t.SlotSession)
            .WithMany(s => s.Slots)
            .HasForeignKey(t => t.SlotSessionId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class SlotBookingConfiguration : IEntityTypeConfiguration<SlotBooking>
{
    public void Configure(EntityTypeBuilder<SlotBooking> builder)
    {
        builder.HasIndex(b => new { b.SlotPoolId, b.StudentId, b.Status });
        builder.HasIndex(b => new { b.TimeSlotId, b.Status });
        builder.HasIndex(b => b.StudentId);

        // Каскад приходит через TimeSlot -> SlotSession -> SlotPool; здесь NoAction, чтобы не конфликтовать с каскадом.
        builder.HasOne(b => b.SlotPool)
            .WithMany(p => p.Bookings)
            .HasForeignKey(b => b.SlotPoolId)
            .OnDelete(DeleteBehavior.NoAction);

        builder.HasOne(b => b.TimeSlot)
            .WithMany(t => t.Bookings)
            .HasForeignKey(b => b.TimeSlotId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(b => b.Student)
            .WithMany()
            .HasForeignKey(b => b.StudentId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(b => b.CurrentAdmin)
            .WithMany()
            .HasForeignKey(b => b.CurrentAdminId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(b => b.FinishedByAdmin)
            .WithMany()
            .HasForeignKey(b => b.FinishedByAdminId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}
