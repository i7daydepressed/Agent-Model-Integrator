using System.Text.Json.Nodes;

namespace Ami.Dto;

internal sealed record LocalDefinition(string Description, JsonObject Schema);
