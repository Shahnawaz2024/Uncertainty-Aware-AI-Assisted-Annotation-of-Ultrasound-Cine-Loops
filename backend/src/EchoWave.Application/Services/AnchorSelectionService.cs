using EchoWave.Application.Abstractions;
using EchoWave.Application.Propagation;
using EchoWave.Domain;
using EchoWave.Domain.Anchors;
using EchoWave.Domain.Propagation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EchoWave.Application.Services;

/// <summary>Anchor proposal (module M4 of LLD 5.2: AnchorSelectionService; UC-13, brief M7).</summary>
public sealed class AnchorSelectionService(IAppDbContext db, IChangeScoreService changes, ILogger<AnchorSelectionService> logger)
{
    /// <summary>
    /// Scores every frame's change with the inference service (E07 if it is not reachable) and proposes anchors with
    /// AnchorProposal.Propose (the optimal placement, DECISIONS 38). Read-only: the Annotator reviews the proposal and saves anchors with PUT .../anchors.
    /// </summary>
    public async Task<AnchorProposalView> ProposeAsync(Domain.Entities.User actor, Guid loopId, CancellationToken ct)
    {
        var loop = await db.CineLoops.AsNoTracking().SingleOrDefaultAsync(l => l.Id == loopId, ct) ?? throw DomainException.NotFound("The cine loop");
        var task = loop.TaskId is { } taskId ? await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct) : null;
        Access.EnsureCanView(actor, task);

        var result = await ScoreAsync(loop, ct);
        var scores = result.Frames.Select(f => f.Score).ToList();
        var proposed = AnchorProposal.Propose(scores, result.Frames.Select(f => f.Motion).ToList());
        var total = AnchorProposal.Change(scores, new FrameInterval(0, loop.LastFrame));
        var saved = await db.AnchorFrames.AsNoTracking().Where(a => a.LoopId == loop.Id).Select(a => a.FrameIndex).OrderBy(f => f).ToListAsync(ct);
        return new AnchorProposalView(
            loop.Id,
            loop.FrameCount,
            AnchorRules.MaxProposed(loop.FrameCount),
            proposed,
            saved,
            result.MotionWeight,
            result.AppearanceWeight,
            result.Frames.Select(f => new FrameChangeView(f.FrameIndex, f.Motion, f.Appearance, f.Score, proposed.Contains(f.FrameIndex))).ToList(),
            FrameInterval.Covering(proposed, loop.FrameCount)
                .Select(i => new IntervalShareView(i.Start, i.End, total > 0 ? AnchorProposal.Change(scores, i) / total : 0))
                .ToList());
    }

    /// <summary>
    /// The anchors a loop starts with when it is first opened (DECISIONS 36, 38): the proposal from its change scores, or,
    /// when the inference service cannot score it, the same number of evenly spaced anchors. Never fails for that reason.
    /// </summary>
    public async Task<IReadOnlyList<int>> InitialAnchorsAsync(Domain.Entities.CineLoop loop, CancellationToken ct)
    {
        try
        {
            var result = await ScoreAsync(loop, ct);
            return AnchorProposal.Propose(result.Frames.Select(f => f.Score).ToList(), result.Frames.Select(f => f.Motion).ToList());
        }
        catch (DomainException error) when (error.Code == ErrorCode.E07)
        {
            logger.LogWarning("Change scores of loop {LoopId} not available, so its anchors are evenly spaced: {Reason}", loop.Id, error.Message);
            return AnchorProposal.Even(loop.FrameCount);
        }
    }

    private async Task<ChangeScoreResult> ScoreAsync(Domain.Entities.CineLoop loop, CancellationToken ct)
    {
        var frames = await db.Frames.AsNoTracking().Where(f => f.LoopId == loop.Id).OrderBy(f => f.FrameIndex)
            .Select(f => new FrameFile(f.FrameIndex, f.ImagePath)).ToListAsync(ct);
        var result = await changes.ScoreAsync(loop.Id, frames, ct);
        if (result.Frames.Count != loop.FrameCount || result.Frames.Select(f => f.FrameIndex).Where((index, i) => index != i).Any())
        {
            throw DomainException.ServiceUnavailable($"The inference service scored {result.Frames.Count} frames of {loop.FrameCount}.");
        }

        return result;
    }
}
