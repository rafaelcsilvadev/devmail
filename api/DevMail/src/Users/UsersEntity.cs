namespace DevMail.Users.Entities;

public class UsersEntity
{
     public Guid Id { get; init; }
     public string Email { get; set; } = null!;
     public string Password { get; set; } = null!;
     public string Name { get; set; } = null!;
     public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
     public DateTime? UpdatedAt { get; set; }
}