namespace EchoWave.Domain.Entities;

/// <summary>
/// The Manager's account rules (FR-UT-01, UC-03): passwords of 10 to 128 characters, at least one active Manager at
/// all times, no suspending one's own account, and no role change while the account still holds unfinished tasks.
/// </summary>
public static class AccountRules
{
    public const int MinPasswordLength = 10;
    public const int MaxPasswordLength = 128;

    public static void EnsurePassword(string? password)
    {
        if (password is null || password.Length is < MinPasswordLength or > MaxPasswordLength)
        {
            throw DomainException.Invalid($"A password needs {MinPasswordLength} to {MaxPasswordLength} characters.");
        }
    }

    /// <param name="activeManagers">Active Manager accounts now, the target included.</param>
    public static void EnsureCanSuspend(User actor, User target, int activeManagers)
    {
        if (actor.Id == target.Id)
        {
            throw new DomainException(ErrorCode.E02, ErrorKind.Conflict, "You cannot suspend your own account.");
        }

        EnsureNotLastManager(target, activeManagers);
    }

    /// <param name="activeManagers">Active Manager accounts now, the target included.</param>
    /// <param name="unfinishedTasks">Tasks that are not completed in which the account is the Annotator or the Expert Reviewer.</param>
    public static void EnsureCanChangeRole(User target, Role newRole, int activeManagers, int unfinishedTasks)
    {
        if (target.Role == newRole)
        {
            return;
        }

        if (target.Role == Role.Manager)
        {
            EnsureNotLastManager(target, activeManagers);
        }

        if (unfinishedTasks > 0)
        {
            var tasks = unfinishedTasks == 1 ? "1 unfinished task" : $"{unfinishedTasks} unfinished tasks";
            throw new DomainException(
                ErrorCode.E02,
                ErrorKind.Conflict,
                $"{target.DisplayName} is the {target.Role.Display()} of {tasks}; finish or reassign them before changing the role.",
                new Dictionary<string, object?> { ["unfinishedTasks"] = unfinishedTasks });
        }
    }

    private static void EnsureNotLastManager(User target, int activeManagers)
    {
        if (target.Role == Role.Manager && target.IsActive && activeManagers <= 1)
        {
            throw new DomainException(ErrorCode.E02, ErrorKind.Conflict, $"At least one active Manager is needed, and {target.DisplayName} is the last one.");
        }
    }
}
