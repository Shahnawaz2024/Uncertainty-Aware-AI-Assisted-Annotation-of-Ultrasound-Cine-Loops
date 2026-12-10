using EchoWave.Application.Abstractions;
using EchoWave.Application.Propagation;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Propagation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace EchoWave.Tests.Infrastructure;

/// <summary>The schema of LLD 9.2 on PostgreSQL: constraints, append-only tables and one active job per loop.</summary>
[Collection("database")]
public class DatabaseTests
{
    [DbFact]
    public async Task A_loop_and_its_annotations_round_trip_with_enums_stored_as_text()
    {
        using var temp = new TempStore();
        Guid loopId;
        await using (var db = TestDatabase.NewContext())
        {
            loopId = (await SeededLoop.CreateAsync(db, temp.Store)).Loop.Id;
        }

        await using var reader = TestDatabase.NewContext();
        var loop = await reader.CineLoops.SingleAsync(l => l.Id == loopId);
        var anchor = await reader.Annotations.Include(a => a.Revisions).SingleAsync(a => a.LoopId == loopId && a.FrameIndex == 5);
        var status = await reader.Database.SqlQuery<string>($"SELECT status AS \"Value\" FROM cine_loops WHERE id = {loopId}").SingleAsync();

        Assert.Equal((LoopStatus.InProgress, 10), (loop.Status, loop.FrameCount));
        Assert.Equal((1, RevisionOrigin.Manual), (anchor.CurrentRevisionNo, anchor.Current!.Origin));
        Assert.Equal("InProgress", status);
    }

    [DbFact]
    public async Task The_database_allows_one_active_job_per_loop()
    {
        using var temp = new TempStore();
        await using var db = TestDatabase.NewContext();
        var seeded = await SeededLoop.CreateAsync(db, temp.Store);
        seeded.QueueJob(db);
        await db.SaveChangesAsync();

        // Bypass the domain check, as two API requests arriving together would.
        db.PropagationJobs.Add(PropagationJob.Queue(
            seeded.Loop.Id, JobPurpose.Propagation, [new FrameInterval(0, 9)], "camus-unet", seeded.Annotator.Id, [], TestData.Now));
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    [DbFact]
    public async Task A_task_names_only_its_annotator_after_the_two_role_migration()
    {
        await using var db = TestDatabase.NewContext();

        var reviewerColumns = await db.Database.SqlQuery<int>(
            $"SELECT count(*)::int AS \"Value\" FROM information_schema.columns WHERE table_name = 'annotation_tasks' AND column_name = 'reviewer_id'").SingleAsync();
        var reviewers = await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM users WHERE role = 'ExpertReviewer'").SingleAsync();

        Assert.Equal((0, 0), (reviewerColumns, reviewers));
    }

    [DbFact]
    public async Task The_audit_log_is_append_only_and_revisions_never_change()
    {
        using var temp = new TempStore();
        await using var db = TestDatabase.NewContext();
        var seeded = await SeededLoop.CreateAsync(db, temp.Store);
        db.AuditLog.Add(new AuditLogEntry(TestData.Now, seeded.Annotator.Id, "test", "CineLoop", seeded.Loop.Id, seeded.Loop.Id));
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlAsync($"UPDATE audit_log SET action = 'changed' WHERE loop_id = {seeded.Loop.Id}"));
        await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlAsync($"DELETE FROM audit_log WHERE loop_id = {seeded.Loop.Id}"));
        await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlAsync($"UPDATE annotation_revisions SET mask_path = 'x' WHERE author_id = {seeded.Annotator.Id}"));
    }
}

/// <summary>The propagation worker's job runner (LLD 7.4) with a stand-in model, on PostgreSQL and a temporary store.</summary>
[Collection("database")]
public class PropagationJobRunnerTests
{
    [DbFact]
    public async Task A_job_stores_scored_masks_for_every_untrusted_frame_and_leaves_anchors_alone()
    {
        using var temp = new TempStore();
        var model = new FakePropagationService(SeededLoop.Width, SeededLoop.Height) { EmptyFrames = { 7 } };
        Guid jobId, loopId;
        await using (var db = TestDatabase.NewContext())
        {
            var seeded = await SeededLoop.CreateAsync(db, temp.Store);
            jobId = seeded.QueueJob(db).Id;
            loopId = seeded.Loop.Id;
            await db.SaveChangesAsync();
            Assert.True(await Runner(db, model, temp).RunNextJobAsync(CancellationToken.None));
        }

        await using var reader = TestDatabase.NewContext();
        var job = await reader.PropagationJobs.Include(j => j.Intervals).SingleAsync(j => j.Id == jobId);
        var results = await reader.FrameResults.Where(r => r.JobId == jobId).OrderBy(r => r.FrameIndex).ToListAsync();
        var annotations = await reader.Annotations.Include(a => a.Revisions).Where(a => a.LoopId == loopId).ToDictionaryAsync(a => a.FrameIndex);

        Assert.Equal((JobStatus.Succeeded, 2), (job.Status, job.IntervalsDone));
        Assert.Equal(new[] { 1, 2, 3, 4, 6, 7, 8 }, results.Select(r => r.FrameIndex));
        var scored = results.Single(r => r.FrameIndex == 3);
        Assert.Equal((0.70, true, FlagReason.AgreementUnavailable), (scored.Score!.Value, scored.IsFlagged, scored.FlagReason));
        var empty = results.Single(r => r.FrameIndex == 7);
        Assert.Equal((0.0, true, FlagReason.EmptyMask), (empty.Score!.Value, empty.IsFlagged, empty.FlagReason));

        foreach (var anchor in new[] { 0, 5, 9 })
        {
            Assert.Equal(RevisionOrigin.Manual, Assert.Single(annotations[anchor].Revisions).Origin); // never overwritten
        }

        var propagated = Assert.Single(annotations[3].Revisions);
        Assert.Equal(RevisionOrigin.Propagated, propagated.Origin);
        Assert.NotNull(propagated.ModelVersionId);
        Assert.True(temp.Store.Exists(propagated.MaskPath!));
        Assert.All(model.Requests, request => Assert.Equal(new[] { request.Start, request.End }, request.Trusted.Select(t => t.FrameIndex)));
        await using var again = TestDatabase.NewContext();
        Assert.False(await Runner(again, model, temp).RunNextJobAsync(CancellationToken.None));
    }

    [DbFact]
    public async Task The_frames_done_are_saved_while_an_interval_runs()
    {
        using var temp = new TempStore();
        var model = new FakePropagationService(SeededLoop.Width, SeededLoop.Height) { Hold = new TaskCompletionSource(), ReportBeforeHold = 2 };
        Guid jobId;
        await using var db = TestDatabase.NewContext();
        var seeded = await SeededLoop.CreateAsync(db, temp.Store);
        jobId = seeded.QueueJob(db).Id;
        await db.SaveChangesAsync();
        var running = Runner(db, model, temp).RunNextJobAsync(CancellationToken.None);

        async Task<int[]> FramesDoneAsync()
        {
            await using var reader = TestDatabase.NewContext();
            return await reader.PropagationIntervals.Where(i => i.JobId == jobId).OrderBy(i => i.Start).Select(i => i.FramesDone).ToArrayAsync();
        }

        var seen = Array.Empty<int>();
        for (var attempt = 0; attempt < 100 && !seen.SequenceEqual([2, 0]); attempt++)
        {
            await Task.Delay(50);
            seen = await FramesDoneAsync();
        }

        Assert.Equal(new[] { 2, 0 }, seen); // the first interval is running, with 2 of its 4 frames done
        Assert.False(running.IsCompleted);
        model.Hold.SetResult();
        Assert.True(await running);
        Assert.Equal(new[] { 4, 3 }, await FramesDoneAsync()); // frames 1-4 and 6-8: all done
    }

    [DbFact]
    public async Task AP04_a_failed_interval_keeps_its_earlier_masks_and_the_job_fails()
    {
        using var temp = new TempStore();
        var model = new FakePropagationService(SeededLoop.Width, SeededLoop.Height) { FailOnCall = 2 };
        Guid jobId, loopId;
        await using (var db = TestDatabase.NewContext())
        {
            var seeded = await SeededLoop.CreateAsync(db, temp.Store);
            jobId = seeded.QueueJob(db).Id;
            loopId = seeded.Loop.Id;
            await db.SaveChangesAsync();
            await Runner(db, model, temp).RunNextJobAsync(CancellationToken.None);
        }

        await using var reader = TestDatabase.NewContext();
        var job = await reader.PropagationJobs.Include(j => j.Intervals).SingleAsync(j => j.Id == jobId);
        var resultFrames = await reader.FrameResults.Where(r => r.JobId == jobId).Select(r => r.FrameIndex).OrderBy(i => i).ToListAsync();

        Assert.Equal(JobStatus.Failed, job.Status);
        var failed = job.Intervals.Single(i => i.Start == 5);
        Assert.Equal(IntervalStatus.Failed, failed.Status);
        Assert.StartsWith("Propagation service not available.", failed.Error);
        Assert.Equal(new[] { 1, 2, 3, 4 }, resultFrames);
        Assert.False(await reader.Annotations.AnyAsync(a => a.LoopId == loopId && a.FrameIndex > 5 && a.FrameIndex < 9));
        Assert.True(temp.Store.Exists($"loops/{loopId}/jobs/{jobId}/fused/000003.png"));
        Assert.False(temp.Store.Exists($"loops/{loopId}/jobs/{jobId}/fused/000006.png"));
    }

    [DbFact]
    public async Task A_job_cancelled_while_queued_never_runs()
    {
        using var temp = new TempStore();
        var model = new FakePropagationService(SeededLoop.Width, SeededLoop.Height);
        await using var db = TestDatabase.NewContext();
        var seeded = await SeededLoop.CreateAsync(db, temp.Store);
        var job = seeded.QueueJob(db);
        job.RequestCancel(TestData.Now);
        await db.SaveChangesAsync();

        Assert.False(await Runner(db, model, temp).RunNextJobAsync(CancellationToken.None));
        Assert.Empty(model.Requests);
    }

    [DbFact]
    public async Task At_start_up_a_job_left_running_is_marked_failed()
    {
        using var temp = new TempStore();
        Guid jobId;
        await using (var db = TestDatabase.NewContext())
        {
            var seeded = await SeededLoop.CreateAsync(db, temp.Store);
            var job = seeded.QueueJob(db);
            job.Start(TestData.Now);
            jobId = job.Id;
            await db.SaveChangesAsync();
            Assert.True(await Runner(db, new FakePropagationService(1, 1), temp).RecoverAsync(CancellationToken.None) >= 1);
        }

        await using var reader = TestDatabase.NewContext();
        Assert.Equal(JobStatus.Failed, (await reader.PropagationJobs.SingleAsync(j => j.Id == jobId)).Status);
    }

    private static PropagationJobRunner Runner(IAppDbContext db, FakePropagationService model, TempStore temp) =>
        new(db, model, temp.Store, Images.Codec, TimeProvider.System, NullLogger<PropagationJobRunner>.Instance);
}
