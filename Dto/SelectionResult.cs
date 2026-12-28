namespace Ami.Dto;

internal sealed record SelectionResult(SelectedRoute? Route, SelectionError? Error) {
    public static SelectionResult Reject(SelectionError reason) => new(null, reason);
    public static SelectionResult Accept(SelectedRoute route) => new(route, null);
}
