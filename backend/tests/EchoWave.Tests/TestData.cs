using EchoWave.Domain;
using EchoWave.Domain.Entities;

namespace EchoWave.Tests;

internal static class TestData
{
    public const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    public static readonly DateTimeOffset Now = new(2026, 11, 12, 9, 0, 0, TimeSpan.Zero);

    public static User NewAnnotator(string name = "annotator") => new(name, "Annotator", Role.Annotator, "hash", Now);

    public static User NewReviewer(string name = "reviewer") => new(name, "Expert Reviewer", Role.ExpertReviewer, "hash", Now);

    public static Dataset NewDataset(string name = "CAMUS 4CH Test") => new(name, null, Now);

    public static CineLoop NewLoop(Dataset dataset, int frames = 20) =>
        new(dataset.Id, "patient0451_4CH", "loops/x/source/patient0451_4CH_half_sequence.nii.gz", Hash, frames, 630, 519, null, Now);

    /// <summary>A 20-frame loop in an LV-cavity task, with the task's Annotator and Expert Reviewer.</summary>
    public static Setup LoopInTask(int frames = 20)
    {
        var dataset = NewDataset();
        var annotator = NewAnnotator();
        var reviewer = NewReviewer();
        var task = AnnotationTask.Create(dataset, "LV cavity", TargetStructure.LVCavity, AnnotationType.Mask, annotator, reviewer, Now);
        var loop = NewLoop(dataset, frames);
        loop.AssignTo(task);
        return new Setup(dataset, task, loop, annotator, reviewer);
    }

    public static DomainException Fails(Action action) => Assert.Throws<DomainException>(action);
}

internal sealed record Setup(Dataset Dataset, AnnotationTask Task, CineLoop Loop, User Annotator, User Reviewer);
