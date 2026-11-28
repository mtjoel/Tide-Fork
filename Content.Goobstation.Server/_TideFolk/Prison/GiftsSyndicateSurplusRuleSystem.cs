using Content.Server.Cargo.Components;
using Content.Server.Cargo.Systems;
using Content.Server.Chat.Systems;
using Content.Server.Communications;
using Content.Server.GameTicking;
using Content.Server.GameTicking.Rules;
using Content.Shared.GameTicking.Components;
using Content.Shared.Station.Components;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;

namespace Content.Goobstation.Server._TideFolk.Prison;

[RegisterComponent]
public sealed partial class GiftsSyndicateSurplusRuleComponent : Component
{
    [DataField(required: true)] public EntProtoId Crate;
    [DataField(required: true)] public int Count;
    public EntityUid? Progression;
}

public sealed class GiftsSyndicateSurplusRuleSystem : GameRuleSystem<GiftsSyndicateSurplusRuleComponent>
{
    private static readonly EntProtoId SyndicateComms = "SyndicateComputerComms";

    [Dependency] private readonly CargoSystem _cargo = default!;
    [Dependency] private readonly ChatSystem _chat = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;

    protected override void Started(EntityUid uid, GiftsSyndicateSurplusRuleComponent rule, GameRuleComponent gameRule,
        GameRuleStartedEvent args)
    {
        if (GameTicker.RunLevel == GameRunLevel.InRound &&
            TryComp<RevProgressionRuleComponent>(rule.Progression, out var progression))
        {
            if (GetDeliveryCoordinates(progression, rule.Count) is {} locations)
            {
                foreach (var location in locations)
                    Spawn(rule.Crate, location);

                if (_prototypes.Index(SyndicateComms).TryGetComponent<CommunicationsConsoleComponent>(out var comms, EntityManager.ComponentFactory))
                {
                    _chat.DispatchGlobalAnnouncement(Loc.GetString("prison-progression-gifts-announcement"),
                        Loc.GetString("prison-progression-gifts-sender"), announcementSound: comms.Sound, colorOverride: comms.Color);
                }
            }
            else
            {
                Log.Warning("Could not place the Syndicate surplus crates at an Automated Trade Station.");
            }
        }

        ForceEndSelf(uid, gameRule);
    }

    private List<EntityCoordinates>? GetDeliveryCoordinates(RevProgressionRuleComponent progression, int count)
    {
        foreach (var station in progression.Stations)
        {
            if (!TryComp<StationDataComponent>(station, out var data))
                continue;

            foreach (var grid in data.Grids)
            {
                if (!HasComp<TradeStationComponent>(grid) || !TryComp<MapGridComponent>(grid, out var gridComp))
                    continue;

                var locations = _cargo.GetFreeDeliveryPalletCoordinates(grid, count);
                for (var attempts = 0; locations.Count < count && attempts < 10; attempts++)
                {
                    if (TryFindTileOnGrid((grid, gridComp), out _, out var location) && !locations.Contains(location))
                        locations.Add(location);
                }

                if (locations.Count == count)
                    return locations;
            }
        }

        return null;
    }
}
