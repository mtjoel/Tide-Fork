namespace Content.Goobstation.Server._TideFolk.Prison;

[RegisterComponent]
public sealed partial class PrisonerRuleComponent : Component
{
    [DataField]
    public TimeSpan TakeoverDuration = TimeSpan.FromMinutes(10);

    public readonly HashSet<EntityUid> PersonnelMinds = new();
    public readonly HashSet<EntityUid> PrisonerStations = new();
    public readonly List<string> EscapeResults = new();
    public bool HasPrisoners;
    public bool HadOpposition;
    public TimeSpan? TakeoverDeadline;
    public bool TakeoverComplete;
}

[RegisterComponent]
public sealed partial class PrisonerEscapeConditionComponent : Component;

[RegisterComponent]
public sealed partial class PrisonerTakeoverConditionComponent : Component;
