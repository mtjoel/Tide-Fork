namespace Content.Goobstation.Common._TideFolk.Mind;

/// <summary>The character is currently controlling one of their intact prisoner brains.</summary>
[RegisterComponent]
public sealed partial class PrisonerMindComponent : Component
{
    public EntityUid Rule;
    public EntityUid Station;
}
