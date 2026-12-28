namespace Ami.Dto;

internal sealed record ExpectedSearch(SearchContext Context, string CallId, string Query, long Start);
