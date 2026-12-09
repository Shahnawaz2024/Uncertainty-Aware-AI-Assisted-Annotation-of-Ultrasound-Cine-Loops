using EchoWave.Application;
using EchoWave.Application.Abstractions;
using EchoWave.Application.Propagation;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using EchoWave.Domain.Propagation;
using EchoWave.Infrastructure.Imaging;
using EchoWave.Infrastructure.Persistence;
using EchoWave.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;

namespace EchoWave.Tests.Infrastructure;

/// <summary>
/// The PostgreSQL test database: ECHOWAVE_TEST_DB, or ConnectionStrings:EchoWaveTests in the API's user secrets.
/// Database tests are skipped when neither is set or the server is not running, unless ECHOWAVE_REQUIRE_TEST_DB=1
/// (set in CI): then they run and fail, so a run cannot pass by skipping them.
/// </summary>
internal static class TestDatabase
{
    public const string UserSecretsId = "4b8c7d43-ba1d-4070-8d54-91d9d3d42323";

    public static readonly bool Required = Environment.GetEnvironmentVariable("ECHOWAVE_REQUIRE_TEST_DB") == "1";

    public static readonly string? ConnectionString =
        Environment.GetEnvironmentVariable("ECHOWAVE_TEST_DB")
        ?? new ConfigurationBuilder().AddUserSecrets(UserSecretsId).Build().GetConnectionString("EchoWaveTests");

    private static readonly Lazy<string?> Unavailable = new(() =>
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            return "No test database: set ConnectionStrings:EchoWaveTests with dotnet user-secrets, or ECHOWAVE_TEST_DB.";
        }

        try
        {
            // The test database may not exist yet; reaching the server is enough.
            var builder = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = "postgres", Timeout = 3 };
            using var connection = new NpgsqlConnection(builder.ConnectionString);
            connection.Open();
            return null;
        }
        catch (Exception error)
        {
            return $"PostgreSQL is not reachable ({error.Message}).";
        }
    });

    public static string? SkipReason => Unavailable.Value;

    public static AppDbContext NewContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString!).UseSnakeCaseNamingConvention().Options);
}

/// <summary>A fact that needs the PostgreSQL test database.</summary>
public sealed class DbFactAttribute : FactAttribute
{
    public DbFactAttribute()
    {
        if (TestDatabase.SkipReason is { } reason && !TestDatabase.Required)
        {
            Skip = reason;
        }
    }
}

/// <summary>Recreates the test database from the migrations once per test run.</summary>
public sealed class DatabaseFixture : IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        if (TestDatabase.SkipReason is { } reason)
        {
            if (TestDatabase.Required)
            {
                throw new InvalidOperationException($"ECHOWAVE_REQUIRE_TEST_DB=1, but the test database is not usable: {reason}");
            }

            return;
        }

        await using var db = TestDatabase.NewContext();
        await db.Database.EnsureDeletedAsync();
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

[CollectionDefinition("database")]
public sealed class DatabaseCollection : ICollectionFixture<DatabaseFixture>;

/// <summary>An artifact store in a temporary folder, removed afterwards.</summary>
public sealed class TempStore : IDisposable
{
    public TempStore()
    {
        Root = Path.Combine(Path.GetTempPath(), "echowave-tests", Guid.NewGuid().ToString("N"));
        Store = new FileArtifactStore(Options.Create(new StorageOptions { ArtifactRoot = Root }));
    }

    public string Root { get; }

    public FileArtifactStore Store { get; }

    public void Dispose()
    {
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}

/// <summary>Synthetic frames and masks.</summary>
internal static class Images
{
    public static readonly StbImageCodec Codec = new();

    public static byte[] Frame(int width, int height, int seed)
    {
        var random = new Random(seed);
        var pixels = new byte[width * height];
        random.NextBytes(pixels);
        return Codec.EncodePng(new GrayImage(width, height, pixels));
    }

    /// <summary>A 0/255 mask with a filled rectangle, or an empty one.</summary>
    public static byte[] Mask(int width, int height, bool empty = false)
    {
        var pixels = new byte[width * height];
        if (!empty)
        {
            for (var y = height / 4; y < 3 * height / 4; y++)
            {
                for (var x = width / 4; x < 3 * width / 4; x++)
                {
                    pixels[(y * width) + x] = 255;
                }
            }
        }

        return Codec.EncodePng(new GrayImage(width, height, pixels));
    }
}

/// <summary>Stands in for the inference service: a rectangle on every untrusted frame with a fixed U, or an E07.</summary>
public sealed class FakePropagationService(int width, int height) : IPropagationService, IChangeScoreService
{
    /// <summary>The change score of each frame; null spreads the change evenly over frames 1 to N − 1.</summary>
    public double[]? ChangeScores { get; set; }

    public List<PropagationRequest> Requests { get; } = [];

    public double Uncertainty { get; set; } = 0.30;

    /// <summary>U for single frames; the others get <see cref="Uncertainty"/>.</summary>
    public Dictionary<int, double> UncertaintyByFrame { get; } = [];

    /// <summary>A for single frames. When any is set, every untrusted frame gets one (0.95 unless given) and the result is
    /// reported as bidirectional tracking; otherwise A is null, as for the per-frame U-Net.</summary>
    public Dictionary<int, double> AgreementByFrame { get; } = [];

    public ISet<int> EmptyFrames { get; } = new HashSet<int>();

    /// <summary>The 1-based call that fails with "Propagation service not available.", or 0 for none.</summary>
    public int FailOnCall { get; set; }

    /// <summary>False makes /v1/health report "not ready".</summary>
    public bool Ready { get; set; } = true;

    /// <summary>When set, each request waits for it, which keeps a job running.</summary>
    public TaskCompletionSource? Hold { get; set; }

    /// <summary>Frames reported as done before waiting for <see cref="Hold"/>, as the real service does while it works.</summary>
    public int ReportBeforeHold { get; set; }

    public async Task<PropagationResult> PropagateAsync(PropagationRequest request, IProgress<PropagationProgress>? progress, CancellationToken ct)
    {
        lock (Requests)
        {
            Requests.Add(request);
            if (Requests.Count == FailOnCall)
            {
                throw DomainException.ServiceUnavailable("The test service is switched off.");
            }
        }

        if (Hold is { } hold)
        {
            progress?.Report(new PropagationProgress(ReportBeforeHold, request.End - request.Start - 1));
            await hold.Task.WaitAsync(ct);
        }

        var trusted = request.Trusted.Select(mask => mask.FrameIndex).ToHashSet();
        var frames = Enumerable.Range(request.Start, request.End - request.Start + 1).Select(index => trusted.Contains(index)
            ? new PropagatedFrame(index, true, [], 0, null, null)
            : new PropagatedFrame(index, false, Images.Mask(width, height, EmptyFrames.Contains(index)), 1, UncertaintyByFrame.GetValueOrDefault(index, Uncertainty),
                AgreementByFrame.Count == 0 ? null : AgreementByFrame.GetValueOrDefault(index, 0.95))).ToList();
        var method = AgreementByFrame.Count == 0 ? FusionMethod.Independent : FusionMethod.BidirectionalOpticalFlow;
        return new PropagationResult("camus-unet", "testmodel001", "cpu", method, frames, TimeSpan.Zero);
    }

    public Task<PropagationServiceStatus> GetStatusAsync(CancellationToken ct) =>
        Task.FromResult(new PropagationServiceStatus("camus-unet", "testmodel001", "cpu", Ready, Busy: false));

    public Task<ChangeScoreResult> ScoreAsync(Guid loopId, IReadOnlyList<FrameFile> frames, CancellationToken ct)
    {
        if (!Ready)
        {
            throw DomainException.ServiceUnavailable("The test service is switched off.");
        }

        var scores = ChangeScores ?? frames.Select(f => f.FrameIndex == 0 ? 0 : 1.0 / (frames.Count - 1)).ToArray();
        var result = frames.OrderBy(f => f.FrameIndex)
            .Select(f => new FrameChange(f.FrameIndex, scores[f.FrameIndex] * 10, scores[f.FrameIndex] / 10, scores[f.FrameIndex]))
            .ToList();
        return Task.FromResult(new ChangeScoreResult(result, 0.5, 0.5, 128, TimeSpan.Zero));
    }

    /// <summary>Back to a ready service with U = 0.30 everywhere, so one test's settings do not leak into the next.</summary>
    public void Reset()
    {
        lock (Requests)
        {
            Requests.Clear();
        }

        Uncertainty = 0.30;
        UncertaintyByFrame.Clear();
        AgreementByFrame.Clear();
        EmptyFrames.Clear();
        FailOnCall = 0;
        Ready = true;
        Hold = null;
        ReportBeforeHold = 0;
        ChangeScores = null;
    }
}

/// <summary>A loop of 10 frames (32 x 24) in an LV-cavity task, opened, with anchors 0, 5 and 9 drawn by hand.</summary>
internal sealed record SeededLoop(User Annotator, User Reviewer, Dataset Dataset, AnnotationTask Task, CineLoop Loop, int[] Anchors)
{
    public const int Width = 32;
    public const int Height = 24;
    public const int FrameCount = 10;

    public static async Task<SeededLoop> CreateAsync(IAppDbContext db, IArtifactStore store, int[]? anchors = null)
    {
        anchors ??= [0, 5, 9];
        var now = TestData.Now;
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var annotator = new User($"annotator-{suffix}", "Annotator", Role.Annotator, "hash", now);
        var reviewer = new User($"reviewer-{suffix}", "Expert Reviewer", Role.ExpertReviewer, "hash", now);
        var dataset = new Dataset($"Dataset {suffix}", null, now);
        var task = AnnotationTask.Create(dataset, "LV cavity", TargetStructure.LVCavity, AnnotationType.Mask, annotator, reviewer, now);
        var loop = new CineLoop(dataset.Id, $"loop-{suffix}", "loops/x/source/loop.nii.gz", Convert.ToHexStringLower(Guid.NewGuid().ToByteArray()) + new string('0', 32), FrameCount, Width, Height, null, now);
        loop.AssignTo(task);
        loop.Open(annotator, task);
        db.Users.AddRange(annotator, reviewer);
        db.Datasets.Add(dataset);
        db.Tasks.Add(task);
        db.CineLoops.Add(loop);

        for (var index = 0; index < FrameCount; index++)
        {
            var stored = await store.WriteAsync(ArtifactPaths.Frame(loop.Id, index), Images.Frame(Width, Height, index), CancellationToken.None);
            db.Frames.Add(new Frame(loop.Id, index, stored.Path, stored.Sha256));
        }

        foreach (var anchor in anchors)
        {
            db.AnchorFrames.Add(new AnchorFrame(loop.Id, anchor));
            var annotation = new Annotation(loop.Id, anchor, AnnotationScope.Working);
            var stored = await store.WriteAsync(
                ArtifactPaths.Mask(loop.Id, anchor, AnnotationScope.Working, null, 1), Images.Mask(Width, Height), CancellationToken.None);
            annotation.SaveMask(RevisionOrigin.Manual, stored.Path, stored.Sha256, annotator.Id, null, now);
            db.Annotations.Add(annotation);
        }

        await db.SaveChangesAsync();
        return new SeededLoop(annotator, reviewer, dataset, task, loop, anchors);
    }

    public PropagationJob QueueJob(IAppDbContext db) =>
        db.PropagationJobs.Add(PropagationJob.Queue(
            Loop.Id, JobPurpose.Propagation, FrameInterval.BetweenAnchors(Anchors), "camus-unet", Annotator.Id, [], TestData.Now)).Entity;
}
