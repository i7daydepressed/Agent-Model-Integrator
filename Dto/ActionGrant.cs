namespace Ami.Dto;

// новое разрешение не возобновляет вызовы, ожидавшие до отзыва
internal sealed record ActionGrant(string ModelId, string Action, string Recipient, Guid Id);
