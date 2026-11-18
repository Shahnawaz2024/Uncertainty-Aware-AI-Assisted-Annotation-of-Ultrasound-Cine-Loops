using EchoWave.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace EchoWave.Application.Abstractions;

/// <summary>The database (LLD 9.2). Each SaveChangesAsync call is one transaction.</summary>
public interface IAppDbContext
{
    DbSet<User> Users { get; }

    DbSet<Dataset> Datasets { get; }

    DbSet<AnnotationTask> Tasks { get; }

    DbSet<CineLoop> CineLoops { get; }

    DbSet<Frame> Frames { get; }

    DbSet<AnchorFrame> AnchorFrames { get; }

    DbSet<Annotation> Annotations { get; }

    DbSet<AnnotationRevision> AnnotationRevisions { get; }

    DbSet<PropagationJob> PropagationJobs { get; }

    DbSet<PropagationInterval> PropagationIntervals { get; }

    DbSet<FrameResult> FrameResults { get; }

    DbSet<AnnotationSetVersion> SetVersions { get; }

    DbSet<ReviewDecision> ReviewDecisions { get; }

    DbSet<LoopReturn> LoopReturns { get; }

    DbSet<ModelVersion> ModelVersions { get; }

    DbSet<ExportJob> ExportJobs { get; }

    DbSet<AuditLogEntry> AuditLog { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>Forgets every tracked change, after a failed transaction.</summary>
    void ClearChanges();

    /// <summary>Starts a transaction; every SaveChangesAsync inside it commits together, or none does.</summary>
    Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken ct);

    /// <summary>
    /// Locks the loop's row until the transaction ends (SELECT ... FOR UPDATE), so submission, review, return and
    /// approval of one loop run one at a time and a version number is written once.
    /// </summary>
    Task LockLoopAsync(Guid loopId, CancellationToken ct);

    /// <summary>
    /// Locks the account and every active Manager until the transaction ends, so two Managers cannot suspend or
    /// demote each other at the same moment and leave no active Manager.
    /// </summary>
    Task LockAccountsAsync(Guid userId, CancellationToken ct);
}

/// <summary>A file written to the artifact store, with its SHA-256.</summary>
public sealed record StoredFile(string Path, string Sha256, long Length);

/// <summary>
/// Frames, masks and versions under {ArtifactRoot} (LLD 9.5). Only the API writes here. Each file is written under
/// a temporary name and renamed into place; a stored file is never overwritten.
/// </summary>
public interface IArtifactStore
{
    Task<StoredFile> WriteAsync(string relativePath, ReadOnlyMemory<byte> content, CancellationToken ct);

    Task<byte[]> ReadAsync(string relativePath, CancellationToken ct);

    bool Exists(string relativePath);

    /// <summary>Removes a file whose database row was never committed.</summary>
    void Delete(string relativePath);
}

/// <summary>An 8-bit grayscale image: one byte per pixel, row by row.</summary>
public sealed record GrayImage(int Width, int Height, byte[] Pixels);

/// <summary>PNG and JPEG decoding and PNG encoding.</summary>
public interface IImageCodec
{
    /// <summary>The image as 8-bit grayscale, or null when the bytes are not an image the codec can read.</summary>
    GrayImage? TryDecodeGray(byte[] data);

    byte[] EncodePng(GrayImage image);
}

/// <summary>A decoded cine loop: its frames as 8-bit grayscale PNG files, in order, and the frame rate a video states.</summary>
public sealed record DecodedLoop(int Width, int Height, IReadOnlyList<byte[]> FramePngs, double? FrameRate = null);

/// <summary>NIfTI and video (MP4, MPEG, AVI) decoding, done by the inference service (POST /v1/decode).</summary>
public interface ILoopDecoder
{
    Task<DecodedLoop> DecodeAsync(string fileName, byte[] content, CancellationToken ct);
}

public interface IPasswordService
{
    string Hash(string password);

    bool Verify(string passwordHash, string password);
}

/// <summary>Wakes the propagation worker when a job is queued, so it need not wait for its next poll.</summary>
public interface IPropagationSignal
{
    void JobQueued();
}
