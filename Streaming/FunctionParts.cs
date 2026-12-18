using System.Text;

namespace Ami.Streaming;

internal sealed class FunctionParts {
    public StringBuilder Id { get; } = new();
    public StringBuilder Name { get; } = new();
    public StringBuilder Arguments { get; } = new();
}
