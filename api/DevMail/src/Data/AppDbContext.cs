using DevMail.Email;
using DevMail.Users.Entities;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<UsersEntity> Users => Set<UsersEntity>();
    public DbSet<EmailEntity> Emails => Set<EmailEntity>();
    public DbSet<EmailRecipientEntity> EmailRecipients => Set<EmailRecipientEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);

        modelBuilder.Entity<UsersEntity>(user =>
        {
            user.ToTable("Users");
            user.HasIndex(u => u.Email).IsUnique();
        });

        modelBuilder.Entity<EmailEntity>(email =>
        {
            email.ToTable("Emails");
            email.Property(e => e.Id).ValueGeneratedNever();
            email.Property(e => e.Subject).HasMaxLength(200);
            email.Property(e => e.Body).HasMaxLength(10000);
            email.Property(e => e.StatusEnum)
                .HasColumnName("Status")
                .HasConversion(
                    status => status.ToString().ToLowerInvariant(),
                    value => Enum.Parse<EmailStatusEnum>(value, true));
            email.HasOne<UsersEntity>().WithMany()
                .HasForeignKey(e => e.SenderId)
                .OnDelete(DeleteBehavior.SetNull);
            email.HasMany(e => e.Recipients).WithOne()
                .HasForeignKey(r => r.EmailId)
                .OnDelete(DeleteBehavior.Cascade);
            email.HasIndex(e => new { e.SenderId, e.StatusEnum, e.SentAt });
        });

        modelBuilder.Entity<EmailRecipientEntity>(recipient =>
        {
            recipient.ToTable("EmailRecipients");
            recipient.HasKey(r => new { r.EmailId, r.Address });
            recipient.Property(r => r.Address).HasMaxLength(50);
            recipient.HasOne<UsersEntity>().WithMany()
                .HasForeignKey(r => r.UserId)
                .OnDelete(DeleteBehavior.SetNull);
            recipient.HasIndex(r => new { r.UserId, r.EmailId });
        });
    }
}
