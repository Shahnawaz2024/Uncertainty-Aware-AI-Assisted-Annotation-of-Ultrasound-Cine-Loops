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

    /// <summary>
    /// The signed-in user. A deleted or suspended account is refused at once, even with a valid token, and so is a
    /// token issued before the account's role changed (its role claim would still grant the old role).
    /// </summary>
    public async Task<User> GetActiveUserAsync(Guid id, CancellationToken ct, string? tokenRole = null)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct);
        if (user is null || !user.IsActive)
        {
            throw new DomainException(ErrorCode.E01, ErrorKind.Unauthorized, "Your account is not active. Sign in again.");
        }

        if (tokenRole is not null && tokenRole != user.Role.ToString())
        {
            throw new DomainException(ErrorCode.E01, ErrorKind.Unauthorized, "Your role has changed. Sign in again.");
        }

        return user;
    }

    public async Task<IReadOnlyList<UserView>> ListAsync(User actor, CancellationToken ct)
    {
        Access.RequireRole(actor, Role.Manager);
        return (await db.Users.OrderBy(u => u.Username).ToListAsync(ct)).Select(UserView.From).ToList();
    }

    public async Task<UserView> GetAsync(User actor, Guid id, CancellationToken ct)
    {
        Access.RequireRole(actor, Role.Manager);
        return UserView.From(await LoadAsync(id, ct));
    }

    /// <summary>The Manager creates an account with its role and first password (UC-03, TC-EW-UT01).</summary>
    public async Task<UserView> CreateAsync(User actor, CreateUserCommand command, CancellationToken ct)
    {
        Access.RequireRole(actor, Role.Manager);
        var username = AccountRules.NormalizeUsername(command.Username);
        AccountRules.EnsurePassword(command.Password);
        var user = new User(username, command.DisplayName, command.Role, passwords.Hash(command.Password), clock.GetUtcNow());
        if (await db.Users.AnyAsync(u => u.Username == username, ct))
        {
            throw Duplicate(username);
        }

        db.Users.Add(user);
        Audit.Record(db, clock.GetUtcNow(), actor, "UserCreated", nameof(User), user.Id, null,
            new { username, displayName = user.DisplayName, role = user.Role.ToString() });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ClearChanges();
            throw Duplicate(username); // created by another request at the same moment
        }

        return UserView.From(user);
    }

    /// <summary>
    /// Changes the display name and the role. A role changes only while the account holds no unfinished task, and
    /// the last active Manager keeps the role. Tokens with the old role stop working.
    /// </summary>
    public async Task<UserView> EditAsync(User actor, Guid id, EditUserCommand command, CancellationToken ct)
    {
        Access.RequireRole(actor, Role.Manager);
        await using var transaction = await db.BeginTransactionAsync(ct);
        await db.LockAccountsAsync(id, ct);
        var user = await LoadAsync(id, ct);
        var before = new { displayName = user.DisplayName, role = user.Role.ToString() };
        if (command.Role is { } role && role != user.Role)
        {
            AccountRules.EnsureCanChangeRole(user, role, await ActiveManagersAsync(ct), (await UnfinishedTasksAsync(user.Id, ct)).Count);
            user.ChangeRole(role);
        }

        if (command.DisplayName is { } displayName)
        {
            user.Rename(displayName);
        }

        var after = new { displayName = user.DisplayName, role = user.Role.ToString() };
        if (!before.Equals(after))
        {
            Audit.Record(db, clock.GetUtcNow(), actor, "UserEdited", nameof(User), user.Id, null, new { before, after });
            await db.SaveChangesAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return UserView.From(user);
    }

    /// <summary>Suspends an account: it can no longer sign in, and its tokens are refused (E01). Its unfinished tasks are listed.</summary>
    public async Task<SuspensionView> SuspendAsync(User actor, Guid id, CancellationToken ct)
    {
        Access.RequireRole(actor, Role.Manager);
        await using var transaction = await db.BeginTransactionAsync(ct);
        await db.LockAccountsAsync(id, ct);
        var user = await LoadAsync(id, ct);
        var unfinished = await UnfinishedTasksAsync(user.Id, ct);
        if (user.IsActive)
        {
            AccountRules.EnsureCanSuspend(actor, user, await ActiveManagersAsync(ct));
            user.Suspend();
            Audit.Record(db, clock.GetUtcNow(), actor, "UserSuspended", nameof(User), user.Id, null,
                new { unfinishedTasks = unfinished.Select(t => t.Id) });
            await db.SaveChangesAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return new SuspensionView(UserView.From(user), unfinished);
    }

    public async Task<UserView> ReactivateAsync(User actor, Guid id, CancellationToken ct)
    {
        Access.RequireRole(actor, Role.Manager);
        var user = await LoadAsync(id, ct);
        if (!user.IsActive)
        {
            user.Reinstate();
            Audit.Record(db, clock.GetUtcNow(), actor, "UserReactivated", nameof(User), user.Id);
            await db.SaveChangesAsync(ct);
        }

        return UserView.From(user);
    }

    /// <summary>The Manager sets a new password, for an account whose password is forgotten.</summary>
    public async Task ResetPasswordAsync(User actor, Guid id, string? password, CancellationToken ct)
    {
        Access.RequireRole(actor, Role.Manager);
        AccountRules.EnsurePassword(password);
        var user = await LoadAsync(id, ct);
        user.ChangePasswordHash(passwords.Hash(password!));
        Audit.Record(db, clock.GetUtcNow(), actor, "PasswordReset", nameof(User), user.Id);
        await db.SaveChangesAsync(ct);
    }

    private async Task<User> LoadAsync(Guid id, CancellationToken ct) =>
        await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct) ?? throw DomainException.NotFound("The account");

    private Task<int> ActiveManagersAsync(CancellationToken ct) => db.Users.CountAsync(u => u.Role == Role.Manager && !u.IsSuspended, ct);

    private async Task<List<TaskSummary>> UnfinishedTasksAsync(Guid userId, CancellationToken ct) =>
        await db.Tasks.AsNoTracking()
            .Where(t => (t.AnnotatorId == userId || t.ReviewerId == userId) && t.Status != AnnotationTaskStatus.Completed)
            .OrderBy(t => t.Name)
            .Select(t => new TaskSummary(t.Id, t.Name, t.Status))
            .ToListAsync(ct);

    private static DomainException Duplicate(string username) =>
        new(ErrorCode.Validation, ErrorKind.Conflict, $"An account named \"{username}\" already exists.");

    /// <summary>Creates a development account or synchronizes its seeded password. Returns true when it was created.</summary>
    public async Task<bool> EnsureUserAsync(string username, string displayName, Role role, string password, CancellationToken ct)
    {
        var existing = await db.Users.SingleOrDefaultAsync(u => u.Username == username, ct);
        if (existing is not null)
        {
            existing.ChangePasswordHash(passwords.Hash(password));
            await db.SaveChangesAsync(ct);
            return false;
        }

        db.Users.Add(new User(username, displayName, role, passwords.Hash(password), clock.GetUtcNow()));
        await db.SaveChangesAsync(ct);
        return true;
    }
}
