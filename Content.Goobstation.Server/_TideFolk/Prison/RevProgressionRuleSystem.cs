using System.Linq;
using Content.Server.AlertLevel;
using Content.Server.Chat.Systems;
using Content.Server.Communications;
using Content.Server.GameTicking;
using Content.Server.GameTicking.Rules;
using Content.Server.Ghost.Roles.Components;
using Content.Server.RoundEnd;
using Content.Shared.GameTicking.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared.Revolutionary.Components;
using Robust.Shared.Prototypes;

namespace Content.Goobstation.Server._TideFolk.Prison;

public sealed class RevProgressionRuleSystem : GameRuleSystem<RevProgressionRuleComponent>
{
    private const string SecurityErtRule = "SpawnPrisonSecurityERT";
    private const string DeathsquadRule = "SpawnDeathsquad";
    private const string GiftsRule = "GiftsSyndicateSurplus";
    private const string ErtLeaderJob = "ERTLeader";
    private static readonly EntProtoId CentcommComms = "CentcommComputerComms";

    [Dependency] private readonly AlertLevelSystem _alerts = default!;
    [Dependency] private readonly ChatSystem _chat = default!;
    [Dependency] private readonly MobStateSystem _mobState = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;

    private readonly Queue<EntityUid> _pendingStarts = new();
    private EntityUid? _roundProgression;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<GameRunLevelChangedEvent>(OnRunLevelChanged);
        SubscribeLocalEvent<RoundEndShuttleCountdownEvent>(OnShuttleCountdown);
    }

    protected override void Added(EntityUid uid, RevProgressionRuleComponent component, GameRuleComponent gameRule,
        GameRuleAddedEvent args)
    {
        if (GameTicker.RunLevel == GameRunLevel.InRound)
            _pendingStarts.Enqueue(uid);
    }

    public override void Update(float frameTime)
    {
        if (GameTicker.RunLevel != GameRunLevel.InRound)
            return;

        // Start rules added mid-round after the caller has had a chance to start them explicitly.
        while (_pendingStarts.TryDequeue(out var rule))
        {
            if (GameTicker.IsGameRuleAdded(rule) && !GameTicker.IsGameRuleActive(rule))
                GameTicker.StartGameRule(rule);
        }

        base.Update(frameTime);
    }

    protected override void ActiveTick(EntityUid uid, RevProgressionRuleComponent rule, GameRuleComponent gameRule,
        float frameTime)
    {
        if (_roundProgression == null)
        {
            _roundProgression = uid;
            DeploySecurityErt(rule);
        }

        if (_roundProgression != uid)
            return;

        if (rule.GiftsDeadline is {} delivery && Timing.CurTime >= delivery)
        {
            rule.GiftsDeadline = null;
            var gifts = GameTicker.AddGameRule(GiftsRule);
            Comp<GiftsSyndicateSurplusRuleComponent>(gifts).Progression = uid;
            GameTicker.StartGameRule(gifts);
        }

        if (rule.ErtLeader is not {} leader || rule.DeathsquadAttempted)
            return;

        if (!TerminatingOrDeleted(leader) && !_mobState.IsDead(leader) &&
            !HasComp<RevolutionaryComponent>(leader) && !HasComp<HeadRevolutionaryComponent>(leader))
        {
            rule.DeathsquadDeadline = null;
            return;
        }

        rule.DeathsquadDeadline ??= Timing.CurTime + rule.DeathsquadDelay;
        if (Timing.CurTime < rule.DeathsquadDeadline)
            return;

        rule.DeathsquadDeadline = null;
        rule.DeathsquadAttempted = true;
        if (!TryDeployShuttle(DeathsquadRule, out _))
            return;

        rule.GiftsDeadline = Timing.CurTime + TimeSpan.FromMinutes(1);
        LockAlert(rule, "epsilon");
    }

    private void DeploySecurityErt(RevProgressionRuleComponent rule)
    {
        if (!TryDeployShuttle(SecurityErtRule, out var grids))
            return;

        var prisons = AllEntityQuery<PrisonerRuleComponent>();
        while (prisons.MoveNext(out _, out var prison))
            rule.Stations.UnionWith(prison.PrisonerStations);

        if (rule.Stations.Count == 0)
            rule.Stations.UnionWith(GameTicker.GetSpawnableStations());

        LockAlert(rule, "gamma");
        AnnounceDeployment("prison-progression-ert-announcement");

        // The leader exists as a humanoid before a ghost has claimed the role.
        var ghostRoles = AllEntityQuery<GhostRoleComponent, TransformComponent>();
        while (ghostRoles.MoveNext(out var body, out var ghostRole, out var transform))
        {
            if (ghostRole.JobProto?.Id != ErtLeaderJob || transform.GridUid is not {} grid || !grids.Contains(grid))
                continue;

            rule.ErtLeader = body;
            return;
        }

        Log.Error("The Prisoner Security ERT shuttle loaded without an ERT leader.");
    }

    private bool TryDeployShuttle(string prototype, out IReadOnlyList<EntityUid> grids)
    {
        if (GameTicker.StartGameRule(prototype, out var shuttle) &&
            TryComp<RuleGridsComponent>(shuttle, out var loaded) && loaded.MapGrids.Count > 0)
        {
            grids = loaded.MapGrids;
            return true;
        }

        Log.Error($"Failed to deploy {prototype} for Prisoner takeover progression.");
        grids = Array.Empty<EntityUid>();
        return false;
    }

    private void LockAlert(RevProgressionRuleComponent rule, string level)
    {
        foreach (var station in rule.Stations)
        {
            if (TryComp<AlertLevelComponent>(station, out var alert))
                _alerts.SetLevel(station, level, playSound: true, announce: true, force: true, locked: true, component: alert);
        }
    }

    private void AnnounceDeployment(LocId message)
    {
        if (_prototypes.Index(CentcommComms).TryGetComponent<CommunicationsConsoleComponent>(out var comms, EntityManager.ComponentFactory))
            _chat.DispatchGlobalAnnouncement(Loc.GetString(message), Loc.GetString(comms.Title),
                announcementSound: comms.Sound, colorOverride: comms.Color);
    }

    private void OnShuttleCountdown(ref RoundEndShuttleCountdownEvent ev)
    {
        if (GameTicker.IsGameRuleActive<RevProgressionRuleComponent>())
            ev.Duration = TimeSpan.FromMinutes(10);
    }

    private void OnRunLevelChanged(GameRunLevelChangedEvent ev)
    {
        if (ev.New == GameRunLevel.PreRoundLobby)
        {
            _pendingStarts.Clear();
            _roundProgression = null;
        }
    }
}
