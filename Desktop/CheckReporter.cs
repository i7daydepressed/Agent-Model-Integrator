namespace Ami.Desktop;

internal sealed class CheckReporter(bool enabled) {
    private readonly object gate = new();

    public void Write(string status) {
        if (!enabled) {
            return;
        }

        lock (gate) {
            try {
                Console.WriteLine(status);
                Console.Out.Flush();
            } catch (IOException) {
                // диагностический канал мог закрыться
            }
        }
    }
}
