namespace Ami.Tests;

internal static class Program {
    [STAThread]
    public static void Main(string[] args) {
        if (args is ["panel"]) {
            ProfilePanelTests.Run();
            return;
        }
        CodexProfileTests.Run();
        Console.WriteLine("PASS  Профили CLI и Desktop в отдельном каталоге");
    }
}
