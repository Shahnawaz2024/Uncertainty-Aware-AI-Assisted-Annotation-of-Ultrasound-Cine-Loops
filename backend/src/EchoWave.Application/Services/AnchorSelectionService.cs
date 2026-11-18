using EchoWave.Application.Abstractions;
using EchoWave.Application.Propagation;
using EchoWave.Domain;
using EchoWave.Domain.Anchors;
using EchoWave.Domain.Propagation;
using Microsoft.EntityFrameworkCore;

namespace EchoWave.Application.Services;

/// <summary>Anchor proposal (module M4 of LLD 5.2: AnchorSelectionService; UC-13, brief M7).</summary>
public sealed class AnchorSelectionService(IAppDbContext db, IChangeScoreService changes)
{
    /// <summary>
    /// Scores every frame's change with the inference service (E07 if it is not reachable) and proposes anchors with
    /// AnchorProposal.Propose. Read-only: the Annotator reviews the proposal and saves anchors with PUT .../anchors.
    /// </summary>
    public async Task<AnchorProposalView> ProposeAsync(Domain.Entities.User actor, Guid loopId, CancellationToken ct)
    {
        var loop = await db.CineLoops.AsNoTracking().SingleOrDefaultAsync(l => l.Id == loopId, ct) ?? throw DomainException.NotFound("The cine loop");
        var task = loop.TaskId is { } taskId ? await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct) : null;
        Access.EnsureCanView(actor, task);

        var frames = await db.Frames.AsNoTracking().Where(f => f.LoopId == loop.Id).OrderBy(f => f.FrameIndex)
            .Select(f => new FrameFile(f.FrameIndex, f.ImagePath)).ToListAsync(ct);
        var result = await changes.ScoreAsync(loop.Id, frames, ct);
        if (result.Frames.Count != loop.FrameCount || result.Frames.Select(f => f.FrameIndex).Where((index, i) => index != i).Any())
        {
            throw DomainException.ServiceUnavailable($"The inference service scored {result.Frames.Count} frames of {loop.FrameCount}.");
        }

        var scores = result.Frames.Select(f => f.Score).ToList();
        var proposed = AnchorProposal.Propose(scores);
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
            FrameInterval.BetweenAnchors(proposed)
                .Select(i => new IntervalShareView(i.Start, i.End, total > 0 ? AnchorProposal.Change(scores, i) / total : 0))
                .ToList());
    }
}
