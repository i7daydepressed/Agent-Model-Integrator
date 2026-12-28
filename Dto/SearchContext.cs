namespace Ami.Dto;

internal sealed record SearchContext(Guid Client, CodexTurn Turn, ModelIdentity Model, Guid Grant);
