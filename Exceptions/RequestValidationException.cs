namespace Ami.Exceptions;

internal sealed class RequestValidationException(string code) : Exception(code) {
    public string Code { get; } = code;

    internal static RequestValidationException ToolsLimit() => new("inline_tools_limit");
}
