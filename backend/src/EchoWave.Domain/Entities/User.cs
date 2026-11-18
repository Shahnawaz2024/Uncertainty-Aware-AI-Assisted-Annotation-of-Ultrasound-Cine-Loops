namespace EchoWave.Domain.Entities;

/// <summary>An account (table users). The password is stored only as a hash (NFR-SE-03).</summary>
public sealed class User
{
    private User()
    {
    }

    public User(string username, string displayName, Role role, string passwordHash, DateTimeOffset createdAt)
    {
        Username = Guard.Text(username, "The username", 64).ToLowerInvariant();
        DisplayName = Guard.Text(displayName, "The display name");
        PasswordHash = Guard.Text(passwordHash, "The password hash", 1000);
        Role = role;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    /// <summary>Unique, stored in lower case.</summary>
    public string Username { get; private set; } = "";

    public string DisplayName { get; private set; } = "";

    public Role Role { get; private set; }

    public string PasswordHash { get; private set; } = "";

    public bool IsSuspended { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>A suspended account can neither sign in (E01) nor act (E02).</summary>
    public bool IsActive => !IsSuspended;

    public void ChangeRole(Role role) => Role = role;

    public void Rename(string displayName) => DisplayName = Guard.Text(displayName, "The display name");

    public void Suspend() => IsSuspended = true;

    public void Reinstate() => IsSuspended = false;

    public void ChangePasswordHash(string passwordHash) => PasswordHash = Guard.Text(passwordHash, "The password hash", 1000);
}
