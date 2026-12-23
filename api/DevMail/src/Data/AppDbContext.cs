using DevMail.Users.Entities;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<UsersEntity> Users => Set<UsersEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);

        modelBuilder.Entity<UsersEntity>(user =>
        {
            user.ToTable("Users");
            user.HasIndex(u => u.Email).IsUnique();
        });
    }
}
