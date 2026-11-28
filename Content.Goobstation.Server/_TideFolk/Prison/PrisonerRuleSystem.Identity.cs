using System.Diagnostics.CodeAnalysis;
using Content.Goobstation.Common._TideFolk.Cloning;
using Content.Goobstation.Common._TideFolk.Mind;
using Content.Server.Body.Components;
using Content.Server.Body.Systems;
using Content.Shared._Shitmed.Medical.Surgery.Traumas;
using Content.Shared.Body.Components;
using Content.Shared.Body.Events;
using Content.Shared.Body.Organ;
using Content.Shared.Body.Systems;
using Content.Shared.Ghost;
using Content.Shared.Mind;
using Content.Shared.Mind.Components;

namespace Content.Goobstation.Server._TideFolk.Prison;

public sealed partial class PrisonerRuleSystem
{
    private const string PrisonerMindRole = "MindRolePrisoner";

    [Dependency] private readonly SharedBodySystem _bodies = default!;

    private readonly HashSet<EntityUid> _changedBrains = new();

    private void InitializePrisonerIdentity()
    {
        SubscribeLocalEvent<MindComponent, MindCurrentEntityChangedEvent>(OnMindCurrentEntityChanged);
        SubscribeLocalEvent<MedicalCloneCreatedEvent>(OnMedicalCloneCreated);
        SubscribeLocalEvent<PrisonerBrainComponent, OrganAddedToBodyEvent>(OnBrainAdded, before: [typeof(BrainSystem)]);
        SubscribeLocalEvent<PrisonerBrainComponent, OrganRemovedFromBodyEvent>(OnBrainRemoved, before: [typeof(BrainSystem)]);
        SubscribeLocalEvent<PrisonerBrainComponent, OrganDamageSeverityChanged>(OnBrainDamageSeverityChanged);
        SubscribeLocalEvent<PrisonerBrainComponent, EntityTerminatingEvent>(OnBrainTerminating);
    }

    public override void Update(float frameTime)
    {
        RefreshChangedBrains();
        base.Update(frameTime);
    }

    private void RegisterPrisonerBrain(EntityUid body, EntityUid mindId, MindComponent mind, EntityUid rule, EntityUid station)
    {
        if (GetIntactBrain(body) is not {} brain)
        {
            Log.Warning($"No intact brain found for prisoner {ToPrettyString(body)}.");
            return;
        }

        var identity = EnsureComp<PrisonerBrainComponent>(brain);
        identity.Mind = mindId;
        identity.Rule = rule;
        identity.Station = station;

        var prison = Comp<PrisonerRuleComponent>(rule);
        prison.HasPrisoners = true;
        prison.PrisonerStations.Add(station);
        prison.PersonnelMinds.Remove(mindId);
        RefreshPrisonerRole(mindId, mind, silent: false);
    }

    private EntityUid? GetIntactBrain(EntityUid? body)
    {
        if (body is not {} entity || TerminatingOrDeleted(entity) || HasComp<GhostComponent>(entity))
            return null;

        if (HasComp<BrainComponent>(entity) && IsBrainIntact(entity))
            return entity;

        if (!TryComp<BodyComponent>(entity, out var bodyComp))
            return null;

        foreach (var brain in _bodies.GetBodyOrganEntityComps<BrainComponent>((entity, bodyComp)))
        {
            if (brain.Comp1.Active && brain.Comp2.Body == entity && IsBrainIntact(brain.Owner))
                return brain.Owner;
        }

        return null;
    }

    private bool IsBrainIntact(EntityUid brain)
    {
        return !TerminatingOrDeleted(brain) &&
            (!TryComp<OrganComponent>(brain, out var organ) || organ.OrganSeverity != OrganSeverity.Destroyed);
    }

    private bool TryGetPrisonerBrain(EntityUid? body, EntityUid mindId, [NotNullWhen(true)] out PrisonerBrainComponent? identity)
    {
        return TryComp(GetIntactBrain(body), out identity) && identity.Mind == mindId &&
            HasComp<PrisonerRuleComponent>(identity.Rule);
    }

    private bool TryGetActivePrisoner(EntityUid mindId, MindComponent mind, [NotNullWhen(true)] out PrisonerMindComponent? prisoner)
    {
        return TryComp(mindId, out prisoner) && mind.VisitingEntity == null &&
            TryGetPrisonerBrain(mind.OwnedEntity, mindId, out _);
    }

    private void OnMedicalCloneCreated(ref MedicalCloneCreatedEvent ev)
    {
        if (!TryGetPrisonerBrain(ev.Original, ev.Mind, out var original) || GetIntactBrain(ev.CloneBody) is not {} brain)
            return;

        var identity = EnsureComp<PrisonerBrainComponent>(brain);
        identity.Mind = ev.Mind;
        identity.Rule = original.Rule;
        identity.Station = original.Station;
    }

    private void OnMindCurrentEntityChanged(EntityUid mindId, MindComponent mind, MindCurrentEntityChangedEvent args)
    {
        if (!_changedBrains.Contains(mindId) || mind.VisitingEntity != null || HasComp<GhostComponent>(mind.CurrentEntity))
            RefreshPrisonerRole(mindId, mind);
    }

    private void OnBrainAdded(Entity<PrisonerBrainComponent> ent, ref OrganAddedToBodyEvent args)
    {
        _changedBrains.Add(ent.Comp.Mind);
    }

    private void OnBrainRemoved(Entity<PrisonerBrainComponent> ent, ref OrganRemovedFromBodyEvent args)
    {
        _changedBrains.Add(ent.Comp.Mind);
    }

    private void OnBrainTerminating(Entity<PrisonerBrainComponent> ent, ref EntityTerminatingEvent args)
    {
        _changedBrains.Add(ent.Comp.Mind);
    }

    private void OnBrainDamageSeverityChanged(Entity<PrisonerBrainComponent> ent, ref OrganDamageSeverityChanged args)
    {
        if (args.OldSeverity == OrganSeverity.Destroyed || args.NewSeverity == OrganSeverity.Destroyed)
            _changedBrains.Add(ent.Comp.Mind);
    }

    private void RefreshChangedBrains()
    {
        // Surgery can change the brain's body, active flag and mind in a single operation.
        foreach (var mindId in _changedBrains)
        {
            if (TryComp<MindComponent>(mindId, out var mind))
                RefreshPrisonerRole(mindId, mind);
        }

        _changedBrains.Clear();
    }

    private void RefreshPrisonerRole(EntityUid mindId, MindComponent mind, bool silent = true)
    {
        if (mind.VisitingEntity == null && TryGetPrisonerBrain(mind.OwnedEntity, mindId, out var brain))
        {
            if (HasComp<PrisonerMindComponent>(mindId))
                return;

            var prisoner = AddComp<PrisonerMindComponent>(mindId);
            prisoner.Rule = brain.Rule;
            prisoner.Station = brain.Station;
            _roles.MindAddRole(mindId, PrisonerMindRole, mind, silent: silent);
            _minds.TryAddObjective(mindId, mind, "PrisonerEscapeObjective");
            _minds.TryAddObjective(mindId, mind, "PrisonerTakeoverObjective");
            return;
        }

        if (!RemComp<PrisonerMindComponent>(mindId))
            return;

        _roles.MindRemoveRole((mindId, mind), PrisonerMindRole);
        for (var i = mind.Objectives.Count - 1; i >= 0; i--)
        {
            var objective = mind.Objectives[i];
            if (HasComp<PrisonerEscapeConditionComponent>(objective) || HasComp<PrisonerTakeoverConditionComponent>(objective))
                _minds.TryRemoveObjective(mindId, mind, i);
        }
    }
}

[RegisterComponent]
public sealed partial class PrisonerBrainComponent : Component
{
    public EntityUid Mind;
    public EntityUid Rule;
    public EntityUid Station;
}
