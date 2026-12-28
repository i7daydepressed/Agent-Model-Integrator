namespace Ami.Dto;

internal sealed record SearchResult(string Text, SearchSource? Source = null) {
    private const string NoSource =
        " Попытка поиска завершена. Не повторяй запрос и не ищи другим способом " +
        "без нового разрешения пользователя. Ответь текстом. " +
        "Подтвержденного источника нет. Не выдавай адрес из вопроса или памяти за результат этого поиска.";

    public static readonly SearchResult Denied = new(
        "AMI. Для этой строки и способа нет разового разрешения. Поиск не выполнен." + NoSource);
    public static readonly SearchResult Unverified = new(
        "AMI. Не удалось подтвердить вызов поиска и разрешение для выбранной модели. Запрос в Exa не отправлен." + NoSource);
    public static readonly SearchResult Invalid = new(
        "AMI. Поддерживается один публичный поисковый запрос без дополнительных команд и фильтров." + NoSource);
    public static readonly SearchResult Unavailable = new(
        "AMI. Получить подтвержденный источник от Exa не удалось. Повторной отправки не будет." + NoSource);
    public static readonly SearchResult Timeout = new(
        "AMI. Истекло время ожидания Exa. Результат неизвестен. Повторной отправки не будет." + NoSource);
}
