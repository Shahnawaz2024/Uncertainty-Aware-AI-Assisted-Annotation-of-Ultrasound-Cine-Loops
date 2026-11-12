using EchoWave.Application.Abstractions;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EchoWave.Application.Services;

/// <summary>Sign-in and accounts (module M1 of LLD 5.2).</summary>
public sealed class AccountService(IAppDbContext db, IPasswordService passwords, TimeProvider clock)
{
    private string? timingHash;

    /// <summary>E01 for a wrong username or password, or a suspended account, with the same message for all three.</summary>
    public async Task<User> SignInAsync(string username, string password, CancellationToken ct)
    {
        var name = (username ?? "").Trim().ToLowerInvariant();
        var user = await db.Users.SingleOrDefaultAsync(u => u.Username == name, ct);

        // Check a password even for unknown names, so the answer takes as long either way.
        var valid = user is not null
            ? passwords.Verify(user.PasswordHash, password ?? "")
            : passwords.Verify(timingHash ??= passwords.Hash(Guid.NewGuid().ToString()), password ?? "") && false;
        if (user is null || !valid || !user.IsActive)
        {
            throw new DomainException(ErrorCode.E01, ErrorKind.Unauthorized, "Username or password is incorrect.");
        }

        return user;
    }

    /// <summary>The signed-in user; a deleted or suspended account is refused at once, even with a valid token.</summary>
    public async Task<User> GetActiveUserAsync(Guid id, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct);
        if (user is null || !user.IsActive)
        {
            throw new DomainException(ErrorCode.E01, ErrorKind.Unauthorized, "Your account is not active. Sign in again.");
        }

        return user;
    }

    public async Task<IReadOnlyList<UserView>> ListAsync(User actor, CancellationToken ct)
    {
        Access.RequireRole(actor, Role.Manager);
        return (await db.Users.OrderBy(u => u.Username).ToListAsync(ct)).Select(UserView.From).ToList();
    }

    /// <summary>Creates a development account if it does not exist yet. Returns true when it was created.</summary>
    public async Task<bool> EnsureUserAsync(string username, string displayName, Role role, string password, CancellationToken ct)
    {
        if (await db.Users.AnyAsync(u => u.Username == username, ct))
        {
            return false;
        }

        db.Users.Add(new User(username, displayName, role, passwords.Hash(password), clock.GetUtcNow()));
        await db.SaveChangesAsync(ct);
        return true;
    }
}
