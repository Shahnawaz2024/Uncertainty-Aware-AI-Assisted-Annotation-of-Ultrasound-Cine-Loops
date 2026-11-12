using EchoWave.Domain.Anchors;
using EchoWave.Domain.Quality;

namespace EchoWave.Domain.Entities;

/// <summary>A dataset (table datasets), with a default reliability threshold per structure and a minimum number of anchors.</summary>
public sealed class Dataset
{
    private Dataset()
    {
    }

    public Dataset(string name, string? description, DateTimeOffset createdAt)
    {
        Name = Guard.Text(name, "The dataset name");
        Description = Guard.OptionalText(description, "The description");
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    /// <summary>Unique across datasets.</summary>
    public string Name { get; private set; } = "";

    public string? Description { get; private set; }

    public double LVCavityThreshold { get; private set; } = Reliability.StartingThreshold;

    public double MyocardiumThreshold { get; private set; } = Reliability.StartingThreshold;

    public double LeftAtriumThreshold { get; private set; } = Reliability.StartingThreshold;

    public int MinimumAnchors { get; private set; } = AnchorRules.MinimumAnchors;

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Thresholds are per structure because the thin myocardium scores lower than the LV cavity (LLD 3.2).</summary>
    public double ThresholdFor(TargetStructure structure) => structure switch
    {
        TargetStructure.LVCavity => LVCavityThreshold,
        TargetStructure.Myocardium => MyocardiumThreshold,
        TargetStructure.LeftAtrium => LeftAtriumThreshold,
        _ => throw new ArgumentOutOfRangeException(nameof(structure), structure, "Unknown structure."),
    };

    public void SetThreshold(TargetStructure structure, double threshold)
    {
        Reliability.ValidateThreshold(threshold);
        switch (structure)
        {
            case TargetStructure.LVCavity:
                LVCavityThreshold = threshold;
                break;
            case TargetStructure.Myocardium:
                MyocardiumThreshold = threshold;
                break;
            case TargetStructure.LeftAtrium:
                LeftAtriumThreshold = threshold;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(structure), structure, "Unknown structure.");
        }
    }

    public void SetMinimumAnchors(int minimum)
    {
        if (minimum < AnchorRules.MinimumAnchors)
        {
            throw DomainException.Invalid($"A cine loop needs at least {AnchorRules.MinimumAnchors} anchors: its first and last frames.");
        }

        MinimumAnchors = minimum;
    }

    public void Edit(string name, string? description)
    {
        Name = Guard.Text(name, "The dataset name");
        Description = Guard.OptionalText(description, "The description");
    }
}
