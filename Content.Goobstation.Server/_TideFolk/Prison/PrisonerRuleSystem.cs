using Content.Goobstation.Common._TideFolk.Mind;
using Content.Goobstation.Common.ServerCurrency;
using Content.Server.Administration.Managers;
using Content.Server.Antag;
using Content.Server.Communications;
using Content.Server.GameTicking;
using Content.Server.GameTicking.Events;
using Content.Server.GameTicking.Rules;
using Content.Server.Shuttles.Systems;
using Content.Server.Spawners.Components;
using Content.Server.Station.Events;
using Content.Server.Station.Systems;
using Content.Shared.GameTicking;
using Content.Shared.GameTicking.Components;
using Content.Shared.Mind;
using Content.Shared.Mindshield.Components;
using Content.Shared.Objectives.Components;
using Content.Shared.Objectives.Systems;
using Content.Shared.Preferences;
using Content.Shared.Roles;
using Content.Shared.Roles.Jobs;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Utility;

namespace Content.Goobstation.Server._TideFolk.Prison;

public sealed partial class PrisonerRuleSystem : GameRuleSystem<PrisonerRuleComponent>
{
    private static readonly ProtoId<JobPrototype> Prisoner = "Prisoner";
    private static readonly ProtoId<DepartmentPrototype> PrisonDepartment = "Prison";
    private const string Progression = "RevProgression";
    private const string PrisonRule = "PrisonerRule";
    private const int EscapeReward = 30;

    [Dependency] private readonly IBanManager _bans = default!;
    [Dependency] private readonly StationSystem _stations = default!;
    [Dependency] private readonly SharedMindSystem _minds = default!;
    [Dependency] private readonly SharedRoleSystem _roles = default!;
    [Dependency] private readonly SharedJobSystem _jobs = default!;
    [Dependency] private readonly RevolutionaryRuleSystem _revs = default!;
    [Dependency] private readonly EmergencyShuttleSystem _evac = default!;
    [Dependency] private readonly MetaDataSystem _metadata = default!;
    [Dependency] private readonly SharedObjectivesSystem _objectives = default!;
    [Dependency] private readonly ICommonCurrencyManager _currency = default!;
    [Dependency] private readonly ISharedPlayerManager _players = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;

    private readonly List<EntityUid> _shielded = new();

    public override void Initialize()
    {
        base.Initialize();
        InitializePrisonerIdentity();
        SubscribeLocalEvent<RulePlayerSpawningEvent>(ReservePrisoners, before: [typeof(AntagSelectionSystem)]);
        SubscribeLocalEvent<StationJobsGetCandidatesEvent>((ref StationJobsGetCandidatesEvent ev) => ev.Jobs.Remove(Prisoner));
        SubscribeLocalEvent<GetDisallowedJobsEvent>((ref GetDisallowedJobsEvent ev) => ev.Jobs.Add(Prisoner));
        SubscribeLocalEvent<IsJobAllowedEvent>(OnJobAllowed);
        SubscribeLocalEvent<PlayerSpawnCompleteEvent>(OnSpawnComplete);
        SubscribeLocalEvent<PrisonerEscapeConditionComponent, ObjectiveGetProgressEvent>(OnEscapeProgress);
        SubscribeLocalEvent<PrisonerTakeoverConditionComponent, ObjectiveGetProgressEvent>(OnTakeoverProgress);
        SubscribeLocalEvent<GameRuleStartedEvent>(OnProgressionStarted);
        SubscribeLocalEvent<GameRunLevelChangedEvent>(OnRoundEnded);
        SubscribeLocalEvent<CommunicationConsoleCallShuttleAttemptEvent>(OnShuttleCall);
    }

    private void OnJobAllowed(ref IsJobAllowedEvent ev)
    {
        if (ev.JobId == Prisoner && GameTicker.RunLevel == GameRunLevel.InRound)
            ev.Cancelled = true;
    }

    private void ReservePrisoners(RulePlayerSpawningEvent ev)
    {
        if (!GameTicker.IsGameRuleActive<PrisonerRuleComponent>() || GameTicker.RunLevel == GameRunLevel.InRound)
            return;

        var eligible = GameTicker.GetSpawnableStations();
        var stations = new List<EntityUid>();
        var markers = EntityQueryEnumerator<SpawnPointComponent, TransformComponent>();
        while (markers.MoveNext(out var uid, out var marker, out var transform))
        {
            if (marker.SpawnType == SpawnPointType.Job && marker.Job == Prisoner &&
                _stations.GetOwningStation(uid, transform) is {} station && eligible.Contains(station) &&
                !stations.Contains(station))
                stations.Add(station);
        }

        if (stations.Count == 0)
            return;

        for (var i = ev.PlayerPool.Count - 1; i >= 0; i--)
        {
            var player = ev.PlayerPool[i];
            if (!ev.Profiles.TryGetValue(player.UserId, out var profile) ||
                !profile.JobPriorities.TryGetValue(Prisoner, out var priority) || priority != JobPriority.High ||
                _bans.GetJobBans(player.UserId) is not {} bans || bans.Contains(Prisoner))
                continue;

            var allowed = new IsJobAllowedEvent(player, Prisoner);
            RaiseLocalEvent(ref allowed);
            if (allowed.Cancelled)
                continue;

            ev.ReservedJobs.Add((player, RobustRandom.Pick(stations), Prisoner));
            ev.PlayerPool.RemoveAt(i);
        }
    }

    private void OnSpawnComplete(PlayerSpawnCompleteEvent ev)
    {
        var active = QueryActiveRules();
        if (!active.MoveNext(out var uid, out _, out var rule, out _) ||
            ev.JobId == null || !_minds.TryGetMind(ev.Mob, out var mindId, out var mind))
            return;

        if (ev.JobId != Prisoner.Id)
        {
            rule.PersonnelMinds.Add(mindId);
            return;
        }

        if (ev.LateJoin || GameTicker.RunLevel == GameRunLevel.InRound)
            return;

        RegisterPrisonerBrain(ev.Mob, mindId, mind, uid, ev.Station);
    }

    public bool CanMakePrisoner(EntityUid body)
    {
        return TryGetPrisonerCandidate(body, out _, out _);
    }

    public bool TryMakePrisoner(EntityUid body)
    {
        if (!TryGetPrisonerCandidate(body, out var mind, out var station))
            return false;

        var active = QueryActiveRules();
        if (!active.MoveNext(out var uid, out _, out var rule, out _))
        {
            if (!GameTicker.StartGameRule(PrisonRule, out uid) || !TryComp(uid, out rule))
                return false;

            // This rule missed the normal roundstart job assignments.
            var minds = AllEntityQuery<MindComponent>();
            while (minds.MoveNext(out var personnel, out _))
            {
                if (_jobs.MindTryGetJobId(personnel, out var job) && job != Prisoner &&
                    !HasComp<PrisonerMindComponent>(personnel))
                    rule.PersonnelMinds.Add(personnel);
            }

            rule.TakeoverComplete = GameTicker.IsGameRuleActive(Progression);
        }

        RegisterPrisonerBrain(body, mind.Owner, mind.Comp, uid, station);
        return HasComp<PrisonerMindComponent>(mind);
    }

    private bool TryGetPrisonerCandidate(EntityUid body, out Entity<MindComponent> candidate, out EntityUid station)
    {
        candidate = default;
        station = default;
        if (GameTicker.RunLevel != GameRunLevel.InRound || GetIntactBrain(body) is not {} brain ||
            HasComp<PrisonerBrainComponent>(brain) || !_minds.TryGetMind(body, out var mindId, out var mind) ||
            mind.OwnedEntity != body || mind.VisitingEntity != null || HasComp<PrisonerMindComponent>(mindId))
            return false;

        var owningStation = _stations.GetOwningStation(body);
        if (owningStation == null)
        {
            var availableStations = GameTicker.GetSpawnableStations();
            if (availableStations.Count == 0)
                return false;

            owningStation = availableStations[0];
        }

        candidate = (mindId, mind);
        station = owningStation.Value;
        return true;
    }

    protected override void ActiveTick(EntityUid uid, PrisonerRuleComponent rule, GameRuleComponent gameRule, float frameTime)
    {
        if (!rule.HasPrisoners || rule.TakeoverComplete || GameTicker.RunLevel != GameRunLevel.InRound)
            return;

        _shielded.Clear();
        var shields = AllEntityQuery<MindShieldComponent>();
        while (shields.MoveNext(out var body, out _))
        {
            if (_minds.TryGetMind(body, out var mindId, out var mind) && mind.OwnedEntity == body &&
                rule.PersonnelMinds.Contains(mindId))
                _shielded.Add(body);
        }

        if (!_revs.IsGroupDetainedOrDead(_shielded, checkOffStation: true, countCuffed: true, countRevolutionaries: true))
        {
            rule.HadOpposition = true;
            rule.TakeoverDeadline = null;
            return;
        }

        if (!rule.HadOpposition)
            return;

        rule.TakeoverDeadline ??= Timing.CurTime + rule.TakeoverDuration;
        if (Timing.CurTime < rule.TakeoverDeadline)
            return;

        if (!GameTicker.IsGameRuleActive(Progression))
            GameTicker.StartGameRule(Progression);
    }

    private void OnProgressionStarted(ref GameRuleStartedEvent ev)
    {
        if (ev.RuleId != Progression)
            return;

        var rules = QueryAllRules();
        while (rules.MoveNext(out _, out var rule, out _))
        {
            rule.TakeoverComplete = true;
            rule.TakeoverDeadline = null;
        }
    }

    private void OnEscapeProgress(Entity<PrisonerEscapeConditionComponent> ent, ref ObjectiveGetProgressEvent ev)
    {
        ev.Progress = 0f;
        if (!TryGetActivePrisoner(ev.MindId, ev.Mind, out var prisoner) ||
            ev.Mind.OwnedEntity is not {} body || _minds.IsCharacterDeadIc(ev.Mind))
            return;

        if (_evac.IsTargetAtCentcomm(body, prisoner.Station))
            ev.Progress = 1f;
    }

    private void OnTakeoverProgress(Entity<PrisonerTakeoverConditionComponent> ent, ref ObjectiveGetProgressEvent ev)
    {
        ev.Progress = 0f;
        if (!TryGetActivePrisoner(ev.MindId, ev.Mind, out var prisoner) ||
            !TryComp<PrisonerRuleComponent>(prisoner.Rule, out var rule))
            return;

        var description = Loc.GetString("prisoner-takeover-description");
        if (rule.TakeoverComplete)
        {
            ev.Progress = 1f;
            description = Loc.GetString("prisoner-takeover-complete");
        }
        else if (rule.TakeoverDeadline is {} deadline && GameTicker.IsGameRuleActive(prisoner.Rule))
        {
            var remaining = Math.Max(0, (int) Math.Ceiling((deadline - Timing.CurTime).TotalSeconds));
            description = Loc.GetString("prisoner-takeover-countdown", ("time", TimeSpan.FromSeconds(remaining).ToString(@"mm\:ss")));
        }

        _metadata.SetEntityDescription(ent, description);
    }

    private void OnRoundEnded(GameRunLevelChangedEvent ev)
    {
        if (ev.Old != GameRunLevel.InRound || ev.New != GameRunLevel.PostRound)
            return;

        RefreshChangedBrains();
        var characterColor = _prototypes.Index(PrisonDepartment).Color.ToHexNoAlpha();
        var rewardedAccounts = new HashSet<NetUserId>();
        var prisoners = AllEntityQuery<PrisonerMindComponent, MindComponent>();
        while (prisoners.MoveNext(out var mindId, out var prisoner, out var mind))
        {
            if (!TryComp<PrisonerRuleComponent>(prisoner.Rule, out var rule) ||
                mind.OwnedEntity is not {} body ||
                !mind.Objectives.Exists(objective => HasComp<PrisonerEscapeConditionComponent>(objective) &&
                    _objectives.IsCompleted(objective, (mindId, mind))))
                continue;

            var character = FormattedMessage.EscapeText(mind.CharacterName ?? Name(body));
            var account = mind.OriginalOwnerUserId;
            var result = account is {} userId && _players.TryGetPlayerData(userId, out var data) &&
                !string.IsNullOrEmpty(data.UserName)
                ? Loc.GetString("prisoner-round-end-escaped-with-account",
                    ("character", character), ("characterColor", characterColor),
                    ("username", FormattedMessage.EscapeText(data.UserName)))
                : Loc.GetString("prisoner-round-end-escaped",
                    ("character", character), ("characterColor", characterColor));
            rule.EscapeResults.Add(result);

            if (account is not {} escapedAccount || !rewardedAccounts.Add(escapedAccount))
                continue;

            try
            {
                _currency.AddCurrency(escapedAccount, EscapeReward);
            }
            catch (Exception exception)
            {
                Log.Error($"Failed to award Prisoner escape Goobcoins to {escapedAccount}: {exception}");
            }
        }
    }

    protected override void AppendRoundEndText(EntityUid uid, PrisonerRuleComponent rule, GameRuleComponent gameRule,
        ref RoundEndTextAppendEvent args)
    {
        foreach (var result in rule.EscapeResults)
            args.AddLine(result);
    }

    private void OnShuttleCall(ref CommunicationConsoleCallShuttleAttemptEvent ev)
    {
        if (GameTicker.RunLevel != GameRunLevel.InRound)
            return;

        var active = QueryActiveRules();
        while (active.MoveNext(out _, out _, out var rule, out _))
        {
            if (rule.TakeoverComplete || rule.TakeoverDeadline is not {} deadline || Timing.CurTime >= deadline)
                continue;

            ev.Cancelled = true;
            ev.Reason = Loc.GetString("prisoner-takeover-shuttle-denied");
            return;
        }
    }
}
