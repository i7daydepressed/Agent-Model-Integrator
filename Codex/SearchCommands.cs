using Ami.Services;

namespace Ami.Codex;

internal static class SearchCommands {
    public static int Run(string[] args) {
        var permissions = new SearchPermissionStore();
        if (args is ["search-off"]) {
            permissions.Revoke();
            Console.WriteLine("AMI: разрешение отменено. Уже отправленный запрос отозвать нельзя.");
            return 0;
        }
        if (args is ["search-status"]) {
            Console.WriteLine(permissions.Status());
            return 0;
        }
        if (args is not ["search-allow", "mcp" or "native"]) {
            return 2;
        }

        // читаем из stdin, чтобы поисковая строка не попала в список процессов
        Console.WriteLine("Один запрос к Exa в течение 5 минут. Предыдущее разрешение будет заменено.");
        Console.WriteLine("Введите точную общедоступную строку поиска без ключей и личных данных.");
        string? query = Console.ReadLine();
        if (query is null || !SearchPermissionStore.IsValidQuery(query)) {
            Console.Error.WriteLine("AMI: нужна одна строка до 300 символов без пробелов по краям. Разрешение не изменено.");
            return 2;
        }
        permissions.Allow(args[1], query);
        Console.WriteLine(permissions.Status());
        return 0;
    }
}
