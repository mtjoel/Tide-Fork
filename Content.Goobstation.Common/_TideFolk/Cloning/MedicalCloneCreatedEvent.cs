namespace Content.Goobstation.Common._TideFolk.Cloning;

/// <summary>Raised when a cloning pod has created a body for a specific mind.</summary>
[ByRefEvent]
public readonly record struct MedicalCloneCreatedEvent(EntityUid Original, EntityUid CloneBody, EntityUid Mind);
