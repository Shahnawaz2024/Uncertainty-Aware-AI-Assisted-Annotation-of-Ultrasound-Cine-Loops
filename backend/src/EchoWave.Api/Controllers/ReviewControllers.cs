using EchoWave.Application;
using EchoWave.Application.Services;
using EchoWave.Application.Versions;
using EchoWave.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EchoWave.Api.Controllers;

/// <summary>accept or reject (JSON); a correction sends its mask as multipart/form-data.</summary>
public sealed record DecisionRequest(string Decision);

public sealed record ReturnRequest(string? Reason);

/// <summary>Submission, review, return, approval, versions and history of a cine loop (brief M5; LLD 6.3, 10.3).</summary>
[Route("api/cine-loops")]
public sealed class CineLoopReviewController(
    AccountService accounts,
    SubmissionService submissions,
    ReviewService review,
    ApprovalService approval,
    HistoryService history) : ApiController(accounts)
{
    /// <summary>Submit the complete set (Annotator): writes Submitted version vN; the loop becomes Under review. 409 for E05, E06, E08 or E09.</summary>
    [HttpPost("{id:guid}/submissions")]
    [Authorize(Roles = "Annotator")]
    [Idempotent]
    public async Task<ActionResult<VersionView>> Submit(Guid id, CancellationToken ct)
    {
        var version = await submissions.SubmitAsync(await ActorAsync(ct), id, ct);
        return Created($"/api/cine-loops/{id}/versions/{version.Number}", version);
    }

    /// <summary>The five completeness checks of the loop's current set (screen 12).</summary>
    [HttpGet("{id:guid}/completeness")]
    public async Task<CompletenessView> Completeness(Guid id, CancellationToken ct) => await submissions.CompletenessAsync(await ActorAsync(ct), id, ct);

    /// <summary>Frames waiting for a decision, lowest score first, the progress "reviewed of to review", and every frame.</summary>
    [HttpGet("{id:guid}/review-queue")]
    public async Task<ReviewQueueView> ReviewQueue(Guid id, CancellationToken ct) => await review.QueueAsync(await ActorAsync(ct), id, ct);

    /// <summary>Accept (200) or reject and re-propagate (202 with the job) one frame (Expert Reviewer).</summary>
    [HttpPost("{id:guid}/frames/{frame:int}/decision")]
    [Authorize(Roles = "ExpertReviewer")]
    [Consumes("application/json")]
    [Idempotent]
    public async Task<IActionResult> Decide(Guid id, int frame, DecisionRequest request, CancellationToken ct) =>
        await DecideAsync(id, frame, request.Decision, null, ct);

    /// <summary>Correct one frame (Expert Reviewer): form field decision=correct and the mask PNG in the field mask.</summary>
    [HttpPost("{id:guid}/frames/{frame:int}/decision")]
    [Authorize(Roles = "ExpertReviewer")]
    [Consumes("multipart/form-data")]
    [Idempotent]
    [RequestSizeLimit(Limits.MaskBytes)]
    public async Task<IActionResult> DecideWithMask(Guid id, int frame, [FromForm] string decision, IFormFile? mask, CancellationToken ct)
    {
        byte[]? png = null;
        if (mask is not null)
        {
            using var buffer = new MemoryStream();
            await mask.CopyToAsync(buffer, ct);
            png = buffer.ToArray();
        }

        return await DecideAsync(id, frame, decision, png, ct);
    }

    /// <summary>Return the set to the Annotator with a reason of 10 to 1000 characters (Expert Reviewer). No version is written.</summary>
    [HttpPost("{id:guid}/returns")]
    [Authorize(Roles = "ExpertReviewer")]
    [Idempotent]
    public async Task<ActionResult<ReturnView>> Return(Guid id, ReturnRequest request, CancellationToken ct)
    {
        var loopReturn = await review.ReturnAsync(await ActorAsync(ct), id, request.Reason, ct);
        return Created($"/api/cine-loops/{id}/returns", loopReturn);
    }

    [HttpGet("{id:guid}/returns")]
    public async Task<IReadOnlyList<ReturnView>> Returns(Guid id, CancellationToken ct) => await review.ReturnsAsync(await ActorAsync(ct), id, ct);

    /// <summary>Approve (Expert Reviewer): writes Approved version vN+1 and locks the loop. 409 E10 lists the failing checks.</summary>
    [HttpPost("{id:guid}/approval")]
    [Authorize(Roles = "ExpertReviewer")]
    [Idempotent]
    public async Task<ActionResult<VersionView>> Approve(Guid id, CancellationToken ct)
    {
        var version = await approval.ApproveAsync(await ActorAsync(ct), id, ct);
        return Created($"/api/cine-loops/{id}/versions/{version.Number}", version);
    }

    [HttpGet("{id:guid}/versions")]
    public async Task<IReadOnlyList<VersionView>> Versions(Guid id, CancellationToken ct) => await history.VersionsAsync(await ActorAsync(ct), id, ct);

    /// <summary>One version's manifest.json: read-only.</summary>
    [HttpGet("{id:guid}/versions/{number:int}")]
    public async Task<VersionManifest> Version(Guid id, int number, CancellationToken ct) => await history.VersionAsync(await ActorAsync(ct), id, number, ct);

    [HttpGet("{id:guid}/versions/{number:int}/frames/{frame:int}/mask")]
    [Produces("image/png")]
    public async Task<IActionResult> VersionMask(Guid id, int number, int frame, CancellationToken ct) =>
        File(await history.VersionMaskAsync(await ActorAsync(ct), id, number, frame, ct), "image/png");

    /// <summary>The loop's audit trail: every create, modify, submit and review action with user and time.</summary>
    [HttpGet("{id:guid}/history")]
    public async Task<IReadOnlyList<HistoryEntryView>> History(Guid id, CancellationToken ct) => await history.HistoryAsync(await ActorAsync(ct), id, ct);

    /// <summary>One frame's stored record: annotation type, structure, label and every revision with its origin.</summary>
    [HttpGet("{id:guid}/frames/{frame:int}/revisions")]
    public async Task<FrameRecordView> FrameRecord(Guid id, int frame, CancellationToken ct) =>
        await history.FrameRecordAsync(await ActorAsync(ct), id, frame, ct);

    private async Task<IActionResult> DecideAsync(Guid id, int frame, string? decision, byte[]? png, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        switch (decision?.Trim().ToLowerInvariant())
        {
            case "accept":
                return Ok(await review.AcceptAsync(actor, id, frame, ct));
            case "correct" when png is null:
                throw DomainException.Invalid("A correction needs its mask: send multipart/form-data with decision=correct and the PNG in the field mask.");
            case "correct":
                return Ok(await review.CorrectAsync(actor, id, frame, png, ct));
            case "reject":
                var job = await review.RejectAsync(actor, id, frame, ct);
                return Accepted($"/api/propagation-jobs/{job.Id}", job);
            default:
                throw DomainException.Invalid("The decision is accept, correct or reject.");
        }
    }
}

/// <summary>Export of approved sets (Manager, Expert Reviewer; UC-23).</summary>
[Route("api/export-jobs")]
[Authorize(Roles = "Manager,ExpertReviewer")]
public sealed class ExportJobsController(AccountService accounts, ExportService exports) : ApiController(accounts)
{
    /// <summary>Package approved loops: loopIds, or a taskId, or a datasetId. 201 with the finished job; 409 E10 for an unapproved loop.</summary>
    [HttpPost]
    [Idempotent]
    public async Task<ActionResult<ExportJobView>> Create(ExportRequest request, CancellationToken ct)
    {
        var job = await exports.CreateAsync(await ActorAsync(ct), request, ct);
        return Created($"/api/export-jobs/{job.Id}", job);
    }

    [HttpGet("{id:guid}")]
    public async Task<ExportJobView> Get(Guid id, CancellationToken ct) => await exports.GetAsync(await ActorAsync(ct), id, ct);

    /// <summary>The ZIP: manifest.json, masks/{loop}/{frame}.png and review_log.csv.</summary>
    [HttpGet("{id:guid}/file")]
    [Produces("application/zip")]
    public async Task<IActionResult> Download(Guid id, CancellationToken ct)
    {
        var (zip, fileName) = await exports.FileAsync(await ActorAsync(ct), id, ct);
        return File(zip, "application/zip", fileName);
    }
}
