using EchoWave.Application;
using EchoWave.Application.Propagation;
using EchoWave.Application.Services;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EchoWave.Api.Controllers;

/// <summary>Every endpoint needs a signed-in, active user unless it says otherwise.</summary>
[ApiController]
[Authorize]
[Produces("application/json")]
public abstract class ApiController(AccountService accounts) : ControllerBase
{
    protected async Task<User> ActorAsync(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirst("sub")?.Value, out var id))
        {
            throw new DomainException(ErrorCode.E01, ErrorKind.Unauthorized, "Sign in to continue.");
        }

        return await accounts.GetActiveUserAsync(id, ct, User.FindFirst("role")?.Value);
    }
}

public sealed record LoginRequest(string Username, string Password);

public sealed record LoginResponse(string Token, DateTimeOffset ExpiresAt, UserView User);

[Route("api/auth")]
public sealed class AuthController(AccountService accounts, TokenService tokens) : ApiController(accounts)
{
    private readonly AccountService accountService = accounts;

    /// <summary>Sign in (all roles). E01 for a wrong username or password or a suspended account.</summary>
    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<LoginResponse> Login(LoginRequest request, CancellationToken ct)
    {
        var user = await accountService.SignInAsync(request.Username, request.Password, ct);
        var (token, expiresAt) = tokens.Issue(user);
        return new LoginResponse(token, expiresAt, UserView.From(user));
    }
}

public sealed record CreateUserRequest(string Username, string DisplayName, Role Role, string Password);

public sealed record EditUserRequest(string? DisplayName, Role? Role);

public sealed record PasswordRequest(string? Password);

/// <summary>Account management by the Manager (FR-UT-01, UC-03, screen 3).</summary>
[Route("api/users")]
[Authorize(Roles = "Manager")]
public sealed class UsersController(AccountService accounts) : ApiController(accounts)
{
    private readonly AccountService accountService = accounts;

    /// <summary>All accounts, for choosing a task's Annotator and Expert Reviewer.</summary>
    [HttpGet]
    public async Task<IReadOnlyList<UserView>> List(CancellationToken ct) => await accountService.ListAsync(await ActorAsync(ct), ct);

    /// <summary>Create an account with its role and first password (10 to 128 characters). 409 if the username is taken.</summary>
    [HttpPost]
    public async Task<ActionResult<UserView>> Create(CreateUserRequest request, CancellationToken ct)
    {
        var user = await accountService.CreateAsync(
            await ActorAsync(ct), new CreateUserCommand(request.Username, request.DisplayName, request.Role, request.Password), ct);
        return Created($"/api/users/{user.Id}", user);
    }

    [HttpGet("{id:guid}")]
    public async Task<UserView> Get(Guid id, CancellationToken ct) => await accountService.GetAsync(await ActorAsync(ct), id, ct);

    /// <summary>Change the display name or the role (only while the account holds no unfinished task).</summary>
    [HttpPatch("{id:guid}")]
    public async Task<UserView> Edit(Guid id, EditUserRequest request, CancellationToken ct) =>
        await accountService.EditAsync(await ActorAsync(ct), id, new EditUserCommand(request.DisplayName, request.Role), ct);

    /// <summary>Suspend: the account can no longer sign in, and its tokens are refused (E01).</summary>
    [HttpPost("{id:guid}/suspend")]
    public async Task<SuspensionView> Suspend(Guid id, CancellationToken ct) => await accountService.SuspendAsync(await ActorAsync(ct), id, ct);

    [HttpPost("{id:guid}/reactivate")]
    public async Task<UserView> Reactivate(Guid id, CancellationToken ct) => await accountService.ReactivateAsync(await ActorAsync(ct), id, ct);

    /// <summary>Set a new password for the account (10 to 128 characters).</summary>
    [HttpPut("{id:guid}/password")]
    public async Task<IActionResult> ResetPassword(Guid id, PasswordRequest request, CancellationToken ct)
    {
        await accountService.ResetPasswordAsync(await ActorAsync(ct), id, request.Password, ct);
        return NoContent();
    }
}

public sealed record CreateDatasetRequest(string Name, string? Description);

[Route("api/datasets")]
public sealed class DatasetsController(AccountService accounts, CatalogService catalog) : ApiController(accounts)
{
    [HttpPost]
    [Authorize(Roles = "Manager")]
    public async Task<ActionResult<DatasetView>> Create(CreateDatasetRequest request, CancellationToken ct)
    {
        var dataset = await catalog.CreateDatasetAsync(await ActorAsync(ct), request.Name, request.Description, ct);
        return Created($"/api/datasets/{dataset.Id}", dataset);
    }

    [HttpGet]
    [Authorize(Roles = "Manager")]
    public async Task<IReadOnlyList<DatasetView>> List(CancellationToken ct) => await catalog.ListDatasetsAsync(await ActorAsync(ct), ct);

    /// <summary>
    /// Upload one cine loop (Manager): a NIfTI file (.nii or .nii.gz), or the PNG/JPEG frames of one loop in the form
    /// field "files", ordered by file name. Optional field "name". E03 if it cannot be decoded or has fewer than 2 frames.
    /// </summary>
    [HttpPost("{id:guid}/cine-loops")]
    [Authorize(Roles = "Manager")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(Limits.UploadBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = Limits.UploadBytes)]
    public async Task<ActionResult<LoopView>> Upload(Guid id, [FromForm] string? name, [FromForm] List<IFormFile> files, CancellationToken ct)
    {
        var uploaded = new List<UploadedFile>();
        foreach (var file in files)
        {
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, ct);
            uploaded.Add(new UploadedFile(file.FileName, buffer.ToArray()));
        }

        var loop = await catalog.UploadLoopAsync(await ActorAsync(ct), id, name, uploaded, ct);
        return Created($"/api/cine-loops/{loop.Id}", loop);
    }
}

[Route("api/tasks")]
public sealed class TasksController(AccountService accounts, CatalogService catalog) : ApiController(accounts)
{
    /// <summary>Create a task with its loops, target structure, annotation type and people (Manager).</summary>
    [HttpPost]
    [Authorize(Roles = "Manager")]
    public async Task<ActionResult<TaskView>> Create(CreateTaskCommand command, CancellationToken ct)
    {
        var task = await catalog.CreateTaskAsync(await ActorAsync(ct), command, ct);
        return Created($"/api/tasks/{task.Id}", task);
    }

    /// <summary>The Manager sees all tasks; Annotators and Expert Reviewers see their own (My tasks).</summary>
    [HttpGet]
    public async Task<IReadOnlyList<TaskView>> List(CancellationToken ct) => await catalog.ListTasksAsync(await ActorAsync(ct), ct);
}

public sealed record SaveAnchorsRequest(IReadOnlyList<int> Anchors);

[Route("api/cine-loops")]
public sealed class CineLoopsController(
    AccountService accounts,
    AnnotationService annotations,
    PropagationJobService jobs,
    LoopQueryService queries,
    ReviewService review,
    AnchorSelectionService anchorSelection) : ApiController(accounts)
{
    [HttpGet("{id:guid}")]
    public async Task<LoopView> Get(Guid id, CancellationToken ct) => await queries.GetAsync(await ActorAsync(ct), id, ct);

    /// <summary>The Annotator opens the loop (Not started → In progress) or reopens a returned set (Returned for correction → In progress).</summary>
    [HttpPost("{id:guid}/open")]
    [Authorize(Roles = "Annotator")]
    public async Task<LoopView> Open(Guid id, CancellationToken ct) => await annotations.OpenAsync(await ActorAsync(ct), id, ct);

    /// <summary>
    /// Proposed anchors from each frame's change score (UC-13): the first and last frames, plus extra ones in stretches
    /// holding more than 25% of the change, within 20% of the frames. Saves nothing. 503 (E07) without the inference service.
    /// </summary>
    [HttpGet("{id:guid}/anchor-proposal")]
    public async Task<AnchorProposalView> AnchorProposal(Guid id, CancellationToken ct) =>
        await anchorSelection.ProposeAsync(await ActorAsync(ct), id, ct);

    /// <summary>Save the anchor set (Annotator); the first and last frames are always included.</summary>
    [HttpPut("{id:guid}/anchors")]
    [Authorize(Roles = "Annotator")]
    public async Task<LoopView> SaveAnchors(Guid id, SaveAnchorsRequest request, CancellationToken ct) =>
        await annotations.SaveAnchorsAsync(await ActorAsync(ct), id, request.Anchors, ct);

    /// <summary>
    /// Save a mask: the body is an 8-bit PNG at frame size, 0 background and 255 structure. A new revision. The Annotator
    /// saves into the working set; the Expert Reviewer's save, while Under review, is a correction (a review revision).
    /// </summary>
    [HttpPut("{id:guid}/frames/{frame:int}/mask")]
    [Authorize(Roles = "Annotator,ExpertReviewer")]
    [Consumes("image/png")]
    [RequestSizeLimit(Limits.MaskBytes)]
    public async Task<SavedMask> SaveMask(Guid id, int frame, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await Request.Body.CopyToAsync(buffer, ct);
        var actor = await ActorAsync(ct);
        if (actor.Role == Role.ExpertReviewer)
        {
            var corrected = await review.CorrectAsync(actor, id, frame, buffer.ToArray(), ct);
            return new SavedMask(frame, corrected.RevisionNo ?? 0);
        }

        return await annotations.SaveMaskAsync(actor, id, frame, buffer.ToArray(), ct);
    }

    /// <summary>Every frame: anchor or not, its current mask, and its latest U, A, R, flag and reason.</summary>
    [HttpGet("{id:guid}/frames")]
    public async Task<IReadOnlyList<FrameView>> Frames(Guid id, CancellationToken ct) => await queries.FramesAsync(await ActorAsync(ct), id, ct);

    [HttpGet("{id:guid}/frames/{frame:int}/image")]
    [Produces("image/png")]
    public async Task<IActionResult> FrameImage(Guid id, int frame, CancellationToken ct) =>
        File(await queries.FrameImageAsync(await ActorAsync(ct), id, frame, ct), "image/png");

    [HttpGet("{id:guid}/frames/{frame:int}/mask")]
    [Produces("image/png")]
    public async Task<IActionResult> FrameMask(Guid id, int frame, CancellationToken ct) =>
        File(await queries.MaskAsync(await ActorAsync(ct), id, frame, ct), "image/png");

    /// <summary>Run propagation (Annotator): 202 with the job; it runs in the background. 409 for E05 or E06, 503 for E07.</summary>
    [HttpPost("{id:guid}/propagation-jobs")]
    [Authorize(Roles = "Annotator")]
    [Idempotent]
    public async Task<ActionResult<JobView>> StartPropagation(Guid id, CancellationToken ct)
    {
        var job = await jobs.StartAsync(await ActorAsync(ct), id, ct);
        return Accepted($"/api/propagation-jobs/{job.Id}", job);
    }
}

[Route("api/propagation-jobs")]
public sealed class PropagationJobsController(AccountService accounts, PropagationJobService jobs) : ApiController(accounts)
{
    /// <summary>The job's status and intervals; the client polls this (LLD 7.3, steps 13 to 16).</summary>
    [HttpGet("{id:guid}")]
    public async Task<JobView> Get(Guid id, CancellationToken ct) => await jobs.GetAsync(await ActorAsync(ct), id, ct);

    /// <summary>Cancel between intervals; earlier masks stay current.</summary>
    [HttpDelete("{id:guid}")]
    [Authorize(Roles = "Annotator,ExpertReviewer")]
    public async Task<JobView> Cancel(Guid id, CancellationToken ct) => await jobs.CancelAsync(await ActorAsync(ct), id, ct);
}

[Route("api/propagation-service")]
public sealed class PropagationServiceController(AccountService accounts, PropagationJobService jobs) : ApiController(accounts)
{
    /// <summary>Model, version, device and readiness of the inference service, for enabling Run propagation.</summary>
    [HttpGet("status")]
    public async Task<PropagationServiceStatus> Status(CancellationToken ct)
    {
        await ActorAsync(ct);
        return await jobs.GetServiceStatusAsync(ct);
    }
}
