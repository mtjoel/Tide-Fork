namespace Content.Goobstation.Server._TideFolk.Prison;

[RegisterComponent]
public sealed partial class RevProgressionRuleComponent : Component
{
    [DataField]
    public TimeSpan DeathsquadDelay = TimeSpan.FromMinutes(5);

    public readonly HashSet<EntityUid> Stations = new();
    public EntityUid? ErtLeader;
    public TimeSpan? DeathsquadDeadline;
    public TimeSpan? GiftsDeadline;
    public bool DeathsquadAttempted;
}
