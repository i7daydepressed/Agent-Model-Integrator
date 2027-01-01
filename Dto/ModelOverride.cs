namespace Ami.Dto;

internal sealed record ModelOverride(ModelIdentity Identity, Guid Revision, ModelSettings Settings);
