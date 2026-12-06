namespace ArchiveMediaDrive.Core;

public sealed class ResolvedItem
{
    public string Identifier { get; init; } = "";
    public string? Title { get; init; }
    public int? Year { get; init; }
    public string? Description { get; init; }
    public string? Runtime { get; init; }

    public string DisplayName => string.IsNullOrWhiteSpace(Title) ? Identifier : Title!.Trim();
}
