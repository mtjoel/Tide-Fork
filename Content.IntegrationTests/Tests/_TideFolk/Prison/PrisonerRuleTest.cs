using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using Content.Goobstation.Common.CCVar;
using Content.Goobstation.Common._TideFolk.Mind;
using Content.Goobstation.Common.ServerCurrency;
using Content.Goobstation.Server._TideFolk.Prison;
using Content.IntegrationTests.Pair;
using Content.Server.Administration.Managers;
using Content.Server.AlertLevel;
using Content.Server.Body.Components;
using Content.Server.Cargo.Components;
using Content.Server.Cloning;
using Content.Server.Communications;
using Content.Server.CrewManifest;
using Content.Server.Database;
using Content.Server.EUI;
using Content.Server.GameTicking;
using Content.Server.GameTicking.Events;
using Content.Server.GameTicking.Rules.Components;
using Content.Server.Ghost;
using Content.Server.Ghost.Roles;
using Content.Server.Ghost.Roles.Components;
using Content.Server.Maps;
using Content.Server.Preferences.Managers;
using Content.Server.RoundEnd;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Systems;
using Content.Server.Spawners.Components;
using Content.Server.Station.Systems;
using Content.Server.StationRecords.Systems;
using Content.Server.Traitor.Uplink.SurplusBundle;
using Content.Server.Verbs;
using Content.Shared.Administration;
using Content.Shared.Body.Systems;
using Content.Shared.CCVar;
using Content.Shared.Cloning;
using Content.Shared.Communications;
using Content.Shared.CriminalRecords;
using Content.Shared.Database;
using Content.Shared.GameTicking;
using Content.Shared.Materials;
using Content.Shared.Mind;
using Content.Shared.Mindshield.Components;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Systems;
using Content.Shared.Objectives.Systems;
using Content.Shared.Preferences;
using Content.Shared.Revolutionary.Components;
using Content.Shared.Roles;
using Content.Shared.Roles.Jobs;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.Events;
using Content.Shared.StationRecords;
using Content.Shared.Verbs;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Localization;
using Robust.Shared.Map;
using Robust.Shared.Physics.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.IntegrationTests.Tests._TideFolk.Prison;

[TestFixture]
public sealed class PrisonerRuleTest
{
    [Test]
    public async Task AdminVerbMakesPrisonerOutsidePrisonPreset()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings
        {
            Dirty = true, DummyTicker = false, Connected = true, InLobby = true
        });
        var server = pair.Server;
        var entities = server.EntMan;
        var ticker = server.System<GameTicker>();
        var minds = server.System<SharedMindSystem>();
        var adminManager = server.ResolveDependency<IAdminManager>();
        var verbs = server.System<VerbSystem>();
        var loc = server.ResolveDependency<ILocalizationManager>();
        Assert.That(loc.TryGetString("admin-verb-text-make-prisoner", out var verbText), Is.True);
        var map = await pair.CreateTestMap();
        var admin = pair.Player!;
        server.CfgMan.SetCVar(CCVars.GameMap, "JobTestMap");
        await server.AddDummySessions(1);
        await pair.RunTicksSync(5);
        var crew = server.PlayerMan.Sessions.Single(player => player.UserId != admin.UserId);
        await pair.SetJobPriority("Passenger", JobPriority.High);
        await pair.SetJobPriorities(crew.UserId, ("Passenger", JobPriority.High));

        EntityUid station = default;
        EntityUid target = default;
        EntityUid crewMind = default;
        await server.WaitAssertion(() =>
        {
            var config = server.ProtoMan.Index<GameMapPrototype>("Chisel").Stations["Chisel"];
            station = server.System<StationSystem>().InitializeNewStation(config, [map.Grid.Owner], "Prison");
            ticker.SetGamePreset("Extended");
            ticker.ToggleReadyAll(true);
            ticker.StartRound(true);

            target = admin.AttachedEntity!.Value;
            var crewBody = crew.AttachedEntity!.Value;
            var transforms = server.System<SharedTransformSystem>();
            transforms.SetCoordinates(target, map.GridCoords);
            transforms.SetCoordinates(crewBody, map.GridCoords);
            entities.EnsureComponent<MindShieldComponent>(crewBody);
            Assert.That(minds.TryGetMind(crewBody, out crewMind, out _), Is.True);

            var hadFun = adminManager.HasAdminFlag(admin, AdminFlags.Fun);
            if (hadFun)
                adminManager.DeAdmin(admin);
            Assert.That(verbs.GetLocalVerbs(target, target, typeof(Verb), force: true)
                .Any(verb => verb.Text == verbText), Is.False);
            Assert.That(ticker.IsGameRuleActive<PrisonerRuleComponent>(), Is.False);

            if (hadFun)
                adminManager.ReAdmin(admin);
            else
                adminManager.PromoteHost(admin);
        });

        await pair.RunTicksSync(3);
        await server.WaitAssertion(() =>
        {
            var makePrisoner = verbs.GetLocalVerbs(target, target, typeof(Verb), force: true)
                .Single(verb => verb.Text == verbText);
            Assert.That(makePrisoner.Category, Is.EqualTo(VerbCategory.Antag));
            makePrisoner.Act!();
            makePrisoner.Act!();

            Assert.That(minds.TryGetMind(target, out var mindId, out var mind), Is.True);
            var prisoner = entities.GetComponent<PrisonerMindComponent>(mindId);
            Assert.That(prisoner.Station, Is.EqualTo(station));
            Assert.That(ticker.IsGameRuleActive(prisoner.Rule), Is.True);
            Assert.That(ticker.GetActiveGameRules().Count(entities.HasComponent<PrisonerRuleComponent>), Is.EqualTo(1));
            var prisonRule = entities.GetComponent<PrisonerRuleComponent>(prisoner.Rule);
            Assert.That(prisonRule.PersonnelMinds, Does.Contain(crewMind));
            Assert.That(prisonRule.PersonnelMinds, Does.Not.Contain(mindId));
            Assert.That(mind!.Objectives.Count(entities.HasComponent<PrisonerEscapeConditionComponent>), Is.EqualTo(1));
            Assert.That(mind.Objectives.Count(entities.HasComponent<PrisonerTakeoverConditionComponent>), Is.EqualTo(1));
            Assert.That(server.System<SharedJobSystem>().MindTryGetJobId(mindId, out var job), Is.True);
            Assert.That(job?.Id, Is.EqualTo("Passenger"));
            Assert.That(verbs.GetLocalVerbs(target, target, typeof(Verb), force: true)
                .Any(verb => verb.Text == verbText), Is.False);
        });

        await server.WaitPost(() => ticker.RestartRound());
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task PrisonerStatusFollowsTheCharactersBrain()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings
        {
            Dirty = true, DummyTicker = false, Connected = true, InLobby = true
        });
        var server = pair.Server;
        var entities = server.EntMan;
        var ticker = server.System<GameTicker>();
        var minds = server.System<SharedMindSystem>();
        var bodies = server.System<SharedBodySystem>();
        var ghosts = server.System<GhostSystem>();
        var map = await pair.CreateTestMap();
        var player = pair.Player!;
        server.CfgMan.SetCVar(CCVars.GameMap, "JobTestMap");
        await pair.SetJobPriority("Prisoner", JobPriority.High);
        var prefs = server.ResolveDependency<IServerPreferencesManager>();
        var profile = (HumanoidCharacterProfile) prefs.GetPreferences(player.UserId).SelectedCharacter;
        await server.WaitPost(() => prefs.SetProfile(player.UserId, 0, profile.WithSpecies("Human")).Wait());

        void AssertPrisoner(EntityUid mindId, bool expected)
        {
            var mind = entities.GetComponent<MindComponent>(mindId);
            Assert.That(entities.HasComponent<PrisonerMindComponent>(mindId), Is.EqualTo(expected));
            Assert.That(mind.MindRoles.Count(role =>
                entities.GetComponent<MetaDataComponent>(role).EntityPrototype?.ID == "MindRolePrisoner"),
                Is.EqualTo(expected ? 1 : 0));
            Assert.That(mind.Objectives.Count(entities.HasComponent<PrisonerEscapeConditionComponent>),
                Is.EqualTo(expected ? 1 : 0));
            Assert.That(mind.Objectives.Count(entities.HasComponent<PrisonerTakeoverConditionComponent>),
                Is.EqualTo(expected ? 1 : 0));
        }

        EntityUid mindId = default;
        EntityUid recipient = default;
        await server.WaitAssertion(() =>
        {
            var config = server.ProtoMan.Index<GameMapPrototype>("Chisel").Stations["Chisel"];
            server.System<StationSystem>().InitializeNewStation(config, [map.Grid.Owner], "Prison");
            entities.SpawnEntity("SpawnPointPrisoner", map.GridCoords);
            ticker.SetGamePreset("Prison");
            ticker.ToggleReadyAll(true);
            ticker.StartRound(true);

            var original = player.AttachedEntity!.Value;
            Assert.That(minds.TryGetMind(original, out mindId, out var mind), Is.True);
            var originalBrain = bodies.GetBodyOrganEntityComps<BrainComponent>(original).Single().Owner;
            Assert.That(entities.GetComponent<PrisonerBrainComponent>(originalBrain).Mind, Is.EqualTo(mindId));
            AssertPrisoner(mindId, true);

            Assert.That(ticker.StartGameRule("RevProgression", out var progression), Is.True);
            ticker.EndGameRule(progression);
            server.System<MobStateSystem>().ChangeMobState(original, MobState.Dead);

            for (var i = 0; i < 2; i++)
            {
                Assert.That(ghosts.OnGhostAttempt(mindId, canReturnGlobal: true), Is.True);
                Assert.That(mind!.VisitingEntity, Is.Not.Null);
                AssertPrisoner(mindId, false);
                minds.UnVisit(mindId);
                Assert.That(player.AttachedEntity, Is.EqualTo(original));
                AssertPrisoner(mindId, true);
            }

            Assert.That(ghosts.OnGhostAttempt(mindId, canReturnGlobal: true), Is.True);
            var pod = entities.SpawnEntity("CloningPod", map.GridCoords);
            Assert.That(server.System<SharedMaterialStorageSystem>().TryChangeMaterialAmount(pod, "Biomass", 1000), Is.True);
            var podSystem = server.System<CloningPodSystem>();
            var podComponent = entities.GetComponent<CloningPodComponent>(pod);
            Assert.That(podSystem.TryCloning(pod, original, (mindId, mind!), podComponent), Is.True);
            var clone = podComponent.BodyContainer.ContainedEntity!.Value;
            var cloneBrain = bodies.GetBodyOrganEntityComps<BrainComponent>(clone).Single().Owner;
            Assert.That(entities.GetComponent<PrisonerBrainComponent>(cloneBrain).Mind, Is.EqualTo(mindId));
            AssertPrisoner(mindId, false);

            var acceptClone = new AcceptCloningEui(mindId, mind!, podSystem);
            server.ResolveDependency<EuiManager>().OpenEui(acceptClone, player);
            acceptClone.HandleMessage(new AcceptCloningChoiceMessage(AcceptCloningUiButton.Accept));
            Assert.That(player.AttachedEntity, Is.EqualTo(clone));
            AssertPrisoner(mindId, true);

            var takeover = mind!.Objectives.Single(entities.HasComponent<PrisonerTakeoverConditionComponent>);
            Assert.That(server.System<SharedObjectivesSystem>().GetProgress(takeover, (mindId, mind)), Is.EqualTo(1));

            entities.DeleteEntity(originalBrain);
            AssertPrisoner(mindId, true);

            recipient = entities.SpawnEntity("MobHuman", map.GridCoords);
            var recipientBrain = bodies.GetBodyOrganEntityComps<BrainComponent>(recipient).Single().Owner;
            var recipientHead = server.Transform(recipientBrain).ParentUid;
            Assert.That(bodies.RemoveOrgan(recipientBrain), Is.True);
            Assert.That(bodies.RemoveOrgan(cloneBrain), Is.True);
            Assert.That(mind.OwnedEntity, Is.EqualTo(cloneBrain));
            Assert.That(bodies.InsertOrgan(recipientHead, cloneBrain, "brain"), Is.True);
            Assert.That(mind.OwnedEntity, Is.EqualTo(recipient));
        });

        await pair.RunTicksSync(2);
        await server.WaitAssertion(() =>
        {
            AssertPrisoner(mindId, true);
            server.System<SharedRoleSystem>().MindAddJobRole(mindId, jobPrototype: "Passenger");
            AssertPrisoner(mindId, true);

            // A mind transfer out of the marked brain must clear status even without going through a ghost role.
            var replacement = entities.SpawnEntity("MobHuman", map.GridCoords);
            minds.TransferTo(mindId, replacement);
            AssertPrisoner(mindId, false);
            minds.TransferTo(mindId, recipient);
            AssertPrisoner(mindId, true);

            Assert.That(ghosts.OnGhostAttempt(mindId, canReturnGlobal: false), Is.True);
            AssertPrisoner(mindId, false);
            var mouse = entities.SpawnEntity("MobMouse", map.GridCoords);
            var role = entities.GetComponent<GhostRoleComponent>(mouse);
            Assert.That(server.System<GhostRoleSystem>().Takeover(player, role.Identifier), Is.True);
            Assert.That(minds.TryGetMind(mouse, out var newMind, out _), Is.True);
            Assert.That(newMind, Is.Not.EqualTo(mindId));
            AssertPrisoner(newMind, false);

            // The same account and an intact marked brain still cannot award a new character Prisoner status.
            minds.TransferTo(newMind, recipient);
            AssertPrisoner(newMind, false);
            minds.TransferTo(newMind, replacement);
            minds.TransferTo(mindId, recipient);
            AssertPrisoner(mindId, true);

            var transplantedBrain = bodies.GetBodyOrganEntityComps<BrainComponent>(recipient).Single().Owner;
            entities.DeleteEntity(transplantedBrain);
        });

        await pair.RunTicksSync(2);
        await server.WaitAssertion(() =>
        {
            AssertPrisoner(mindId, false);
            ticker.RestartRound();
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ProgressionDeploysSecurityErtThenDeathsquad()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings
        {
            Dirty = true, DummyTicker = false, Connected = true, InLobby = true
        });
        var server = pair.Server;
        var entities = server.EntMan;
        var ticker = server.System<GameTicker>();
        var alerts = server.System<AlertLevelSystem>();
        var mobs = server.System<MobStateSystem>();
        var roundEnd = server.System<RoundEndSystem>();
        var timing = server.ResolveDependency<IGameTiming>();
        var map = await pair.CreateTestMap();
        server.CfgMan.SetCVar(CCVars.GameMap, "JobTestMap");
        server.CfgMan.SetCVar(CCVars.PreloadGrids, false);
        server.CfgMan.SetCVar(CCVars.FTLStartupTime, 0.1f);
        server.CfgMan.SetCVar(CCVars.FTLTravelTime, 0.1f);
        server.CfgMan.SetCVar(CCVars.FTLArrivalTime, 0.1f);

        EntityUid station = default;
        EntityUid tradeStation = default;
        EntityUid console = default;
        EntityUid leader = default;
        EntityUid fury = default;
        RevProgressionRuleComponent progression = default!;
        var cooldown = roundEnd.DefaultCooldownDuration;

        int ActiveRules(string prototype) => ticker.GetActiveGameRules().Count(uid =>
            entities.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == prototype);

        void CallEvac() => entities.EventBus.RaiseLocalEvent(console,
            new CommunicationsConsoleCallEmergencyShuttleMessage { Actor = leader });

        List<EntityCoordinates> GiftCrates()
        {
            var coordinates = new List<EntityCoordinates>();
            var query = entities.AllEntityQueryEnumerator<SurplusBundleComponent, TransformComponent, MetaDataComponent>();
            while (query.MoveNext(out _, out var transform, out var meta))
            {
                if (meta.EntityPrototype?.ID == "CrateSyndicateSuperSurplusBundle")
                    coordinates.Add(transform.Coordinates);
            }

            return coordinates;
        }

        await server.WaitAssertion(() =>
        {
            var config = server.ProtoMan.Index<GameMapPrototype>("Chisel").Stations["Chisel"];
            var stations = server.System<StationSystem>();
            station = stations.InitializeNewStation(config, [map.Grid.Owner], "Prison");
            server.System<SharedMapSystem>().CreateMap(out var tradeMap);
            Assert.That(server.System<MapLoaderSystem>().TryLoadGrid(tradeMap,
                new ResPath("/Maps/_Goobstation/Shuttles/trading_outpost.yml"), out var trade,
                DeserializationOptions.Default with { InitializeMaps = true }), Is.True);
            tradeStation = trade!.Value.Owner;
            entities.EnsureComponent<TradeStationComponent>(tradeStation);
            stations.AddGridToStation(station, tradeStation);

            console = entities.SpawnEntity("ComputerComms", map.GridCoords);
            ticker.SetGamePreset("Extended");
            ticker.StartRound(true);
            alerts.SetLevel(station, "gamma", false, false, force: true);
            Assert.That(entities.GetComponent<AlertLevelComponent>(station).IsLevelLocked, Is.False);

            var rule = ticker.AddGameRule("RevProgression");
            progression = entities.GetComponent<RevProgressionRuleComponent>(rule);
            Assert.That(ticker.IsGameRuleActive(rule), Is.False);
        });

        await pair.RunTicksSync(2);
        await server.WaitAssertion(() =>
        {
            var ertRule = ticker.GetActiveGameRules().Single(uid =>
                entities.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "SpawnPrisonSecurityERT");
            Assert.That(entities.GetComponent<LoadMapRuleComponent>(ertRule).GridPath?.ToString(), Is.EqualTo("/Maps/_TideFolk/Shuttles/valkyrie.yml"));
            var defaultErt = server.ProtoMan.Index<EntityPrototype>("SpawnERTSecurity");
            Assert.That(defaultErt.TryGetComponent<LoadMapRuleComponent>(out var defaultLoad, entities.ComponentFactory), Is.True);
            Assert.That(server.ProtoMan.Index(defaultLoad!.PreloadedGrid!.Value).Path.ToString(), Is.EqualTo("/Maps/_TideFolk/Shuttles/valkyrie.yml"));
            var valkyrie = entities.GetComponent<RuleGridsComponent>(ertRule).MapGrids.Single();
            Assert.That(server.System<ShuttleSystem>().CanFTL(valkyrie, out var reason), Is.True,
                $"The Valkyrie must be able to initiate FTL at mass {entities.GetComponent<PhysicsComponent>(valkyrie).Mass}. {reason}");
            Assert.That(progression.ErtLeader, Is.Not.Null);
            leader = progression.ErtLeader!.Value;
            Assert.That(server.Transform(leader).GridUid, Is.EqualTo(valkyrie));
            Assert.That(entities.GetComponent<GhostRoleComponent>(leader).Taken, Is.False);
            Assert.That(progression.DeathsquadDeadline, Is.Null);
            Assert.That(progression.GiftsDeadline, Is.Null);
            Assert.That(entities.GetComponent<AlertLevelComponent>(station).IsLevelLocked, Is.True);
            alerts.SetLevel(station, "green", false, false);
            Assert.That(alerts.GetLevel(station), Is.EqualTo("gamma"));

            roundEnd.DefaultCooldownDuration = TimeSpan.Zero;
            CallEvac();
            Assert.That(roundEnd.IsRoundEndRequested(), Is.True, "The ERT must be able to use station comms under Gamma.");
            Assert.That(roundEnd.ExpectedCountdownEnd - roundEnd.LastCountdownStart, Is.EqualTo(TimeSpan.FromMinutes(10)));
            roundEnd.CancelRoundEndCountdown(checkCooldown: false);

            var roles = entities.AllEntityQueryEnumerator<GhostRoleComponent, TransformComponent>();
            while (roles.MoveNext(out var body, out var role, out var transform))
            {
                if (role.JobProto?.Id == "ERTSecurity" && transform.GridUid == server.Transform(leader).GridUid)
                {
                    mobs.ChangeMobState(body, MobState.Dead);
                    break;
                }
            }
        });

        await pair.RunTicksSync(2);
        await server.WaitAssertion(() =>
        {
            Assert.That(progression.DeathsquadDeadline, Is.Null, "Other ERT losses must not start the clock.");
            mobs.ChangeMobState(leader, MobState.Dead);
        });

        await pair.RunTicksSync(2);
        await server.WaitAssertion(() =>
        {
            Assert.That(progression.DeathsquadDelay, Is.EqualTo(TimeSpan.FromMinutes(5)));
            Assert.That(progression.DeathsquadDeadline, Is.GreaterThan(timing.CurTime + TimeSpan.FromSeconds(299)));
            Assert.That(ActiveRules("SpawnDeathsquad"), Is.Zero);
            mobs.ChangeMobState(leader, MobState.Alive);
        });

        await pair.RunTicksSync(2);
        await server.WaitAssertion(() =>
        {
            Assert.That(progression.DeathsquadDeadline, Is.Null);
            entities.EnsureComponent<RevolutionaryComponent>(leader);
        });

        await pair.RunTicksSync(2);
        await server.WaitAssertion(() =>
        {
            Assert.That(progression.DeathsquadDeadline, Is.Not.Null, "Conversion must start the clock.");
            Assert.That(ActiveRules("SpawnDeathsquad"), Is.Zero);
            progression.DeathsquadDeadline = timing.CurTime;
            Assert.That(ticker.StartGameRule("RevProgression"), Is.True);
        });

        await pair.RunTicksSync(3);
        await server.WaitAssertion(() =>
        {
            Assert.That(ActiveRules("SpawnPrisonSecurityERT"), Is.EqualTo(1));
            var furyRule = ticker.GetActiveGameRules().Single(uid =>
                entities.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "SpawnDeathsquad");
            Assert.That(entities.GetComponent<LoadMapRuleComponent>(furyRule).GridPath?.ToString(), Is.EqualTo("/Maps/_TideFolk/Shuttles/fury.yml"));
            fury = entities.GetComponent<RuleGridsComponent>(furyRule).MapGrids.Single();
            Assert.That(progression.GiftsDeadline, Is.InRange(timing.CurTime + TimeSpan.FromSeconds(59),
                timing.CurTime + TimeSpan.FromMinutes(1)));
            Assert.That(GiftCrates(), Is.Empty);
            Assert.That(alerts.GetLevel(station), Is.EqualTo("epsilon"));
            Assert.That(entities.GetComponent<AlertLevelComponent>(station).IsLevelLocked, Is.True);
            alerts.SetLevel(station, "green", false, false);
            Assert.That(alerts.GetLevel(station), Is.EqualTo("epsilon"));
            CallEvac();
            Assert.That(roundEnd.IsRoundEndRequested(), Is.True, "Evac must stay callable under Epsilon.");
            Assert.That(roundEnd.ExpectedCountdownEnd - roundEnd.LastCountdownStart, Is.EqualTo(TimeSpan.FromMinutes(10)));
            roundEnd.DefaultCooldownDuration = cooldown;

            var shuttles = server.System<ShuttleSystem>();
            var mass = entities.GetComponent<PhysicsComponent>(fury).Mass;
            Assert.That(shuttles.CanFTL(fury, out var reason), Is.True,
                $"The Fury must be able to initiate FTL. Mass {mass}, default limit {shuttles.FTLMassLimit}. {reason}");

            var shuttleConsoles = entities.AllEntityQueryEnumerator<ShuttleConsoleComponent, TransformComponent>();
            EntityUid? furyConsole = null;
            while (shuttleConsoles.MoveNext(out var uid, out _, out var transform))
            {
                if (transform.GridUid != fury)
                    continue;

                furyConsole = uid;
                break;
            }

            var targetMap = server.Transform(map.Grid.Owner).MapID;
            Assert.That(server.Transform(fury).MapID, Is.Not.EqualTo(targetMap));
            Assert.That(furyConsole, Is.Not.Null);
            entities.EventBus.RaiseLocalEvent(furyConsole!.Value, new ShuttleConsoleFTLPositionMessage
            {
                UiKey = ShuttleConsoleUiKey.Key,
                Coordinates = new MapCoordinates(new Vector2(128, 0), targetMap)
            });
            Assert.That(entities.HasComponent<FTLComponent>(fury), Is.True, "The console should start the cross-map jump.");
        });

        await pair.RunTicksSync(60);
        await server.WaitAssertion(() =>
        {
            Assert.That(server.Transform(fury).MapID, Is.EqualTo(server.Transform(map.Grid.Owner).MapID));
            Assert.That(GiftCrates(), Is.Empty);
            progression.GiftsDeadline = timing.CurTime;
        });

        await pair.RunTicksSync(4);
        await server.WaitAssertion(() =>
        {
            var gifts = GiftCrates();
            Assert.That(gifts, Has.Count.EqualTo(2));
            Assert.That(gifts.Select(gift => gift.EntityId), Is.All.EqualTo(tradeStation));
            Assert.That(gifts.Distinct().Count(), Is.EqualTo(2));
            ticker.RestartRound();
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task PrisonerEvacEscapeIsReportedAfterArrivalWithoutDocking()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings
        {
            Dirty = true, DummyTicker = false, Connected = true, InLobby = true
        });
        var server = pair.Server;
        var entities = server.EntMan;
        var ticker = server.System<GameTicker>();
        var evac = server.System<EmergencyShuttleSystem>();
        var docking = server.System<DockingSystem>();
        var minds = server.System<SharedMindSystem>();
        var objectives = server.System<SharedObjectivesSystem>();
        var currency = server.ResolveDependency<ICommonCurrencyManager>();
        var player = pair.Player!;
        server.CfgMan.SetCVar(CCVars.GameMap, "");
        server.CfgMan.SetCVar(CCVars.EmergencyShuttleEnabled, true);
        server.CfgMan.SetCVar(CCVars.FTLStartupTime, 0.2f);
        server.CfgMan.SetCVar(CCVars.FTLArrivalTime, 0.2f);
        server.CfgMan.SetCVar(GoobCVars.GoobcoinMinPlayers, 100);
        var database = server.ResolveDependency<IServerDbManager>();
        await database.UpdatePlayerRecordAsync(player.UserId, player.Name, IPAddress.Loopback, null);
        await pair.SetJobPriority("Prisoner", JobPriority.High);

        EntityUid body = default;
        EntityUid shuttle = default;
        EntityUid centcommMap = default;
        Entity<MindComponent> prisoner = default;
        EntityUid escape = default;
        var initialBalance = 0;

        await server.WaitAssertion(() =>
        {
            ticker.ToggleReadyAll(true);
            ticker.SetGamePreset("Prison", true);
            body = player.AttachedEntity!.Value;
            Assert.That(minds.TryGetMind(body, out var mindId, out var mind), Is.True);
            prisoner = (mindId, mind!);
            escape = mind!.Objectives.Single(entities.HasComponent<PrisonerEscapeConditionComponent>);
            var station = entities.GetComponent<PrisonerMindComponent>(mindId).Station;
            shuttle = entities.GetComponent<StationEmergencyShuttleComponent>(station).EmergencyShuttle!.Value;
            var centcomm = entities.GetComponent<StationCentcommComponent>(station);
            centcommMap = centcomm.MapEntity!.Value;
            foreach (var dock in docking.GetDocks(centcomm.Entity!.Value).ToArray())
                entities.RemoveComponent<DockingComponent>(dock.Owner);

            initialBalance = currency.GetBalance(player.UserId);
            evac.TransitTime = 4;
            server.System<RoundEndSystem>().RequestRoundEnd(TimeSpan.FromSeconds(0.1));
        });

        await pair.RunSeconds(0.5f);
        await server.WaitAssertion(() =>
        {
            Assert.That(evac.EmergencyShuttleArrived, Is.True);
            Assert.That(server.Transform(shuttle).MapUid, Is.Not.EqualTo(centcommMap));
            var consoles = entities.AllEntityQueryEnumerator<EmergencyShuttleConsoleComponent, TransformComponent>();
            EntityCoordinates? boardingPoint = null;
            while (consoles.MoveNext(out _, out _, out var transform))
            {
                if (transform.GridUid == shuttle)
                {
                    boardingPoint = transform.Coordinates;
                    break;
                }
            }

            Assert.That(boardingPoint, Is.Not.Null);
            server.System<SharedTransformSystem>().SetCoordinates(body, boardingPoint!.Value);
            Assert.That(evac.IsTargetEscaping(body), Is.True);
            Assert.That(objectives.GetProgress(escape, prisoner), Is.Zero);
            evac.ConsoleAccumulator = 0.5f;
        });

        for (var tick = 0; tick < pair.SecondsToTicks(6) && server.Transform(shuttle).MapUid != centcommMap; tick++)
            await pair.RunTicksSync(1);

        await server.WaitAssertion(() =>
        {
            Assert.That(server.Transform(shuttle).MapUid, Is.EqualTo(centcommMap));
            Assert.That(docking.GetDocks(shuttle).Any(dock => dock.Comp.DockedWith != null), Is.False);
            Assert.That(objectives.GetProgress(escape, prisoner), Is.EqualTo(1));
            Assert.That(ticker.RunLevel, Is.EqualTo(GameRunLevel.PostRound));
            var summary = new RoundEndTextAppendEvent();
            entities.EventBus.RaiseEvent(EventSource.Local, summary);
            Assert.That(summary.Text, Does.Contain("successfully escaped."));
            Assert.That(currency.GetBalance(player.UserId), Is.EqualTo(initialBalance + 30));
        });

        server.CfgMan.SetCVar(CCVars.EmergencyShuttleEnabled, false);
        await server.WaitPost(() => ticker.RestartRound());
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task EscapeResultsAndRewardsAreFinalizedOnce()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings
        {
            Dirty = true, DummyTicker = false, Connected = true, InLobby = true
        });
        var server = pair.Server;
        var entities = server.EntMan;
        var ticker = server.System<GameTicker>();
        var stationMap = await pair.CreateTestMap();
        var centcommMap = await pair.CreateTestMap();
        var undockedShuttle = await pair.CreateTestMap();
        server.CfgMan.SetCVar(CCVars.GameMap, "JobTestMap");
        server.CfgMan.SetCVar(GoobCVars.GoobcoinMinPlayers, 100);
        await server.AddDummySessions(4);
        await pair.RunTicksSync(5);

        var players = server.PlayerMan.Sessions.OrderBy(player => player.Name, StringComparer.Ordinal).ToArray();
        var names = new[] { "CentComm Escapee", "Disconnected Escapee", "Dead Prisoner", "Undocked Prisoner", "Ghosted Prisoner" };
        var prefs = server.ResolveDependency<IServerPreferencesManager>();
        var database = server.ResolveDependency<IServerDbManager>();
        for (var i = 0; i < players.Length; i++)
        {
            var player = players[i];
            await database.UpdatePlayerRecordAsync(player.UserId, player.Name, IPAddress.Loopback, null);
            await pair.SetJobPriorities(player.UserId, ("Prisoner", JobPriority.High));
            var profile = (HumanoidCharacterProfile) prefs.GetPreferences(player.UserId).SelectedCharacter;
            await server.WaitPost(() => prefs.SetProfile(player.UserId, 0, profile.WithName(names[i])).Wait());
        }

        await server.WaitAssertion(() =>
        {
            var config = server.ProtoMan.Index<GameMapPrototype>("Chisel").Stations["Chisel"];
            var station = server.System<StationSystem>().InitializeNewStation(config, [stationMap.Grid.Owner], "Prison");
            entities.SpawnEntity("SpawnPointPrisoner", stationMap.GridCoords);
            ticker.SetGamePreset("Prison");
            ticker.ToggleReadyAll(true);
            ticker.StartRound(true);

            var bodies = players.Select(player => player.AttachedEntity!.Value).ToArray();
            var transforms = server.System<SharedTransformSystem>();
            var centcomm = entities.GetComponent<StationCentcommComponent>(station);
            centcomm.Entity = centcommMap.Grid.Owner;
            entities.EnsureComponent<EmergencyShuttleComponent>(undockedShuttle.Grid.Owner);
            transforms.SetCoordinates(bodies[0], centcommMap.GridCoords);
            transforms.SetCoordinates(bodies[1], centcommMap.GridCoords);
            transforms.SetCoordinates(bodies[2], centcommMap.GridCoords);
            server.System<MobStateSystem>().ChangeMobState(bodies[2], MobState.Dead);
            transforms.SetCoordinates(bodies[3], undockedShuttle.GridCoords);
            Assert.That(ticker.StartGameRule("RevProgression"), Is.True);

            // The original account is still eligible when it no longer owns the mind.
            var minds = server.System<SharedMindSystem>();
            Assert.That(minds.TryGetMind(bodies[1], out var escapee, out var mind), Is.True);
            minds.SetUserId(escapee, null, mind);
            transforms.SetCoordinates(bodies[4], centcommMap.GridCoords);
            Assert.That(minds.TryGetMind(bodies[4], out var ghosted, out _), Is.True);
            var ghost = entities.SpawnEntity(GameTicker.ObserverPrototypeName, centcommMap.GridCoords);
            minds.Visit(ghosted, ghost);
            var currency = server.ResolveDependency<ICommonCurrencyManager>();
            var balances = players.Select(player => currency.GetBalance(player.UserId)).ToArray();
            var preview = new RoundEndTextAppendEvent();
            entities.EventBus.RaiseEvent(EventSource.Local, preview);
            Assert.That(preview.Text, Does.Not.Contain("successfully escaped."));
            Assert.That(players.Select(player => currency.GetBalance(player.UserId)), Is.EqualTo(balances));

            ticker.EndRound();
            var summary = new RoundEndTextAppendEvent();
            entities.EventBus.RaiseEvent(EventSource.Local, summary);
            var color = server.ProtoMan.Index<DepartmentPrototype>("Prison").Color.ToHexNoAlpha();
            for (var i = 0; i < 2; i++)
            {
                Assert.That(summary.Text, Does.Contain(
                    $"[color={color}]{FormattedMessage.EscapeText(names[i])}[/color] " +
                    $"[color=#707070]({players[i].Name})[/color] [color=white]successfully escaped.[/color]"));
                Assert.That(currency.GetBalance(players[i].UserId), Is.EqualTo(balances[i] + 30));
            }
            for (var i = 2; i < players.Length; i++)
            {
                Assert.That(summary.Text, Does.Not.Contain(names[i]));
                Assert.That(currency.GetBalance(players[i].UserId), Is.EqualTo(balances[i]));
            }

            // A scoreboard reopen uses the result from round end even after someone moves.
            transforms.SetCoordinates(bodies[0], stationMap.GridCoords);
            ticker.ShowRoundEndScoreboard();
            var reopened = new RoundEndTextAppendEvent();
            entities.EventBus.RaiseEvent(EventSource.Local, reopened);
            Assert.That(reopened.Text, Is.EqualTo(summary.Text));
            Assert.That(players.Select((player, i) => currency.GetBalance(player.UserId) - balances[i]),
                Is.EqualTo(new[] { 30, 30, 0, 0, 0 }));
        });

        await server.WaitPost(() => ticker.RestartRound());
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task PrisonPresetSpawnsOnChisel()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings
        {
            Dirty = true, DummyTicker = false, Connected = true, InLobby = true
        });
        var server = pair.Server;
        var ticker = server.System<GameTicker>();
        server.CfgMan.SetCVar(CCVars.GameMap, "");
        await pair.SetJobPriority("Prisoner", JobPriority.High);

        await server.WaitAssertion(() =>
        {
            ticker.ToggleReadyAll(true);
            ticker.SetGamePreset("Prison", true);

            // Check the spawn position before physics can move the character.
            Assert.That(pair.Player!.AttachedEntity, Is.Not.Null, "The ready Prisoner should leave the lobby.");
            var body = pair.Player.AttachedEntity!.Value;
            var minds = server.System<SharedMindSystem>();
            Assert.That(minds.TryGetMind(body, out var mind, out _), Is.True);
            var prisoner = server.EntMan.GetComponent<PrisonerMindComponent>(mind);
            var stations = server.System<StationSystem>();
            var spawn = server.Transform(body).Coordinates;
            var markers = server.EntMan.EntityQueryEnumerator<SpawnPointComponent, TransformComponent>();
            var found = false;
            while (markers.MoveNext(out var marker, out var point, out var transform))
            {
                if (point.Job == "Prisoner" && transform.Coordinates.EntityId == spawn.EntityId &&
                    (transform.Coordinates.Position - spawn.Position).LengthSquared() < 0.01f &&
                    stations.GetOwningStation(marker, transform) == prisoner.Station)
                {
                    found = true;
                    break;
                }
            }

            Assert.That(found, Is.True, $"The Prisoner spawned at {spawn}, away from a station-owned marker.");

            var mindComp = server.EntMan.GetComponent<MindComponent>(mind);
            var takeover = mindComp.Objectives.Single(o => server.EntMan.HasComponent<PrisonerTakeoverConditionComponent>(o));
            var objectives = server.System<SharedObjectivesSystem>();
            Assert.That(objectives.GetProgress(takeover, (mind, mindComp)), Is.Zero);
            Assert.That(ticker.StartGameRule("RevProgression", out var progression), Is.True);
            Assert.That(objectives.GetProgress(takeover, (mind, mindComp)), Is.EqualTo(1));
            ticker.EndGameRule(progression);
            Assert.That(objectives.GetProgress(takeover, (mind, mindComp)), Is.EqualTo(1));
        });

        await server.WaitPost(() => ticker.RestartRound());
        await pair.CleanReturnAsync();
    }

    [TestCase("Extended", true, JobPriority.High, false)]
    [TestCase("Prison", false, JobPriority.High, false)]
    [TestCase("Prison", true, JobPriority.Medium, false)]
    [TestCase("Prison", true, JobPriority.Low, false)]
    [TestCase("Prison", true, JobPriority.Never, false)]
    [TestCase("Prison", true, JobPriority.High, true)]
    public async Task Roundstart(string preset, bool placeMarker, JobPriority priority, bool recruited)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings
        {
            Dirty = true, DummyTicker = false, Connected = true, InLobby = true
        });
        var server = pair.Server;
        var ents = server.EntMan;
        var ticker = server.System<GameTicker>();
        var map = await pair.CreateTestMap();
        server.CfgMan.SetCVar(CCVars.GameMap, "JobTestMap");
        await pair.SetJobPriorities(("Prisoner", priority), ("Passenger", JobPriority.Low));
        ICommonSession? otherPrisoner = null;
        ICommonSession? crew = null;
        if (recruited)
        {
            await server.AddDummySessions(2);
            await pair.RunTicksSync(5);
            var others = server.PlayerMan.Sessions.Where(p => p.UserId != pair.Player!.UserId).ToArray();
            (otherPrisoner, crew) = (others[0], others[1]);
            await pair.SetJobPriorities(otherPrisoner.UserId, ("Prisoner", JobPriority.High));
            await pair.SetJobPriorities(crew.UserId, ("Prisoner", JobPriority.High), ("Passenger", JobPriority.Medium));
            var bans = server.ResolveDependency<IBanManager>();
            await server.WaitPost(() => bans.CreateRoleBan(crew.UserId, crew.Name, null, null, null, "Prisoner",
                1, NoteSeverity.Minor, "Test Prisoner job restriction", DateTimeOffset.UtcNow));
            for (var i = 0; i < 100 && bans.GetJobBans(crew.UserId)?.Contains("Prisoner") != true; i++)
                await pair.RunTicksSync(1);
            Assert.That(bans.GetJobBans(crew.UserId)?.Contains("Prisoner"), Is.True);
            var prefs = server.ResolveDependency<IServerPreferencesManager>();
            await server.WaitPost(() =>
            {
                var profile = (HumanoidCharacterProfile) prefs.GetPreferences(otherPrisoner.UserId).SelectedCharacter;
                prefs.SetProfile(otherPrisoner.UserId, 0, profile.WithName("Second Prisoner")
                    .WithSpawnPriorityPreference(SpawnPriorityPreference.Cryosleep)).Wait();
            });
        }
        EntityUid station = default;
        await server.WaitPost(() =>
        {
            var config = server.ProtoMan.Index<GameMapPrototype>("Chisel").Stations["Chisel"];
            station = server.System<StationSystem>().InitializeNewStation(config, [map.Grid.Owner], "Prison");
            if (placeMarker)
                ents.SpawnEntity("SpawnPointPrisoner", map.GridCoords);
            ticker.SetGamePreset(preset);
            ticker.ToggleReadyAll(true);
            ticker.StartRound(true);
        });
        await pair.RunTicksSync(3);
        EntityUid ruleUid = default;
        EntityUid shielded = default;
        await server.WaitAssertion(() =>
        {
            var body = pair.Player!.AttachedEntity!.Value;
            var minds = server.System<SharedMindSystem>();
            Assert.That(minds.TryGetMind(body, out var mindId, out var mind), Is.True);
            Assert.That(ents.HasComponent<PrisonerMindComponent>(mindId), Is.EqualTo(recruited));
            var allowed = new IsJobAllowedEvent(pair.Player, "Prisoner");
            ents.EventBus.RaiseEvent(EventSource.Local, ref allowed);
            Assert.That(allowed.Cancelled, Is.True);
            if (!recruited)
                return;

            Assert.That(server.Transform(body).GridUid, Is.EqualTo(map.Grid.Owner));
            Assert.That(mind!.RoleType.Id, Is.EqualTo("FreeAgent"));
            Assert.That(server.System<SharedRoleSystem>().MindIsAntagonist(mindId), Is.False);
            Assert.That(mind.Objectives.Count, Is.EqualTo(2));
            var records = server.System<StationRecordsSystem>().GetRecordsOfType<GeneralStationRecord>(station);
            Assert.That(records.Count(r => r.Item2.JobPrototype == "Prisoner"), Is.EqualTo(2));
            foreach (var (id, record) in records.Where(r => r.Item2.JobPrototype == "Prisoner"))
                Assert.That(server.System<StationRecordsSystem>().TryGetRecord<CriminalRecord>(new StationRecordKey(id, station), out _), Is.True);
            var manifest = server.System<CrewManifestSystem>().GetCrewManifest(station).entries;
            Assert.That(manifest!.Entries.Count(e => e.JobPrototype == "Prisoner"), Is.EqualTo(2));
            Assert.That(server.Transform(otherPrisoner!.AttachedEntity!.Value).GridUid, Is.EqualTo(map.Grid.Owner));
            var objectives = server.System<SharedObjectivesSystem>();
            var escape = mind.Objectives.Single(o => ents.HasComponent<PrisonerEscapeConditionComponent>(o));
            Assert.That(objectives.GetInfo(escape, mindId, mind), Is.Not.Null);
            Assert.That(objectives.GetProgress(escape, (mindId, mind)), Is.Zero);
            var centcomm = ents.GetComponent<StationCentcommComponent>(station);
            var destination = centcomm.Entity;
            centcomm.Entity = map.Grid.Owner;
            Assert.That(objectives.GetProgress(escape, (mindId, mind)), Is.EqualTo(1));
            centcomm.Entity = destination;
            Assert.That(objectives.GetProgress(escape, (mindId, mind)), Is.Zero);

            ruleUid = ents.GetComponent<PrisonerMindComponent>(mindId).Rule;
            var rule = ents.GetComponent<PrisonerRuleComponent>(ruleUid);
            Assert.That(rule.TakeoverDeadline, Is.Null);
            shielded = crew!.AttachedEntity!.Value;
            Assert.That(minds.TryGetMind(shielded, out var guardMind, out _), Is.True);
            Assert.That(ents.HasComponent<PrisonerMindComponent>(guardMind), Is.False);
            var call = new CommunicationConsoleCallShuttleAttemptEvent(default, null!, null);
            ents.EventBus.RaiseEvent(EventSource.Local, ref call);
            Assert.That(call.Cancelled, Is.False);
            server.System<SharedTransformSystem>().SetCoordinates(shielded, map.GridCoords);
            ents.EnsureComponent<MindShieldComponent>(shielded);
        });

        if (recruited)
        {
            await pair.RunTicksSync(2);
            await server.WaitAssertion(() =>
            {
                var rule = ents.GetComponent<PrisonerRuleComponent>(ruleUid);
                Assert.That(rule.HadOpposition, Is.True);
                Assert.That(rule.TakeoverDuration, Is.EqualTo(TimeSpan.FromMinutes(10)));
                ents.RemoveComponent<MindShieldComponent>(shielded);
            });
            await pair.RunTicksSync(2);
            await server.WaitAssertion(() =>
            {
                Assert.That(ents.GetComponent<PrisonerRuleComponent>(ruleUid).TakeoverDeadline, Is.Not.Null);
                var call = new CommunicationConsoleCallShuttleAttemptEvent(default, null!, null);
                ents.EventBus.RaiseEvent(EventSource.Local, ref call);
                Assert.That(call.Cancelled, Is.True);
                ents.EnsureComponent<MindShieldComponent>(shielded);
            });
            await pair.RunTicksSync(2);
            await server.WaitAssertion(() =>
            {
                var rule = ents.GetComponent<PrisonerRuleComponent>(ruleUid);
                Assert.That(rule.TakeoverDeadline, Is.Null);
                var call = new CommunicationConsoleCallShuttleAttemptEvent(default, null!, null);
                ents.EventBus.RaiseEvent(EventSource.Local, ref call);
                Assert.That(call.Cancelled, Is.False);
                rule.TakeoverDuration = TimeSpan.Zero;
                ents.RemoveComponent<MindShieldComponent>(shielded);
            });
            await pair.RunTicksSync(2);
            await server.WaitAssertion(() =>
            {
                Assert.That(ticker.IsGameRuleActive("RevProgression"), Is.True);
                foreach (var player in new[] { pair.Player!, otherPrisoner! })
                {
                    var minds = server.System<SharedMindSystem>();
                    Assert.That(minds.TryGetMind(player, out var mindId, out var mind), Is.True);
                    var takeover = mind!.Objectives.Single(o => ents.HasComponent<PrisonerTakeoverConditionComponent>(o));
                    Assert.That(server.System<SharedObjectivesSystem>().GetProgress(takeover, (mindId, mind)), Is.EqualTo(1));
                }
                ents.EnsureComponent<MindShieldComponent>(shielded);
                var call = new CommunicationConsoleCallShuttleAttemptEvent(default, null!, null);
                ents.EventBus.RaiseEvent(EventSource.Local, ref call);
                Assert.That(call.Cancelled, Is.False);
            });
            await pair.RunTicksSync(2);
            Assert.That(ents.GetComponent<PrisonerRuleComponent>(ruleUid).TakeoverComplete, Is.True);
        }

        await server.WaitPost(() => ticker.RestartRound());
        await pair.CleanReturnAsync();
    }
}
