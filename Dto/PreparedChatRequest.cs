namespace Ami.Dto;

internal sealed record PreparedChatRequest(
    byte[] Payload,
    bool Streaming,
    string Alias,
    IReadOnlyDictionary<string, ToolName> Names,
    IReadOnlySet<string> PreviousCalls,
    string ToolChoice,
    string? SelectedTool,
    bool AllowParallelCalls,
    CacheConvention CacheConvention,
    bool WebSearchUnavailable);
