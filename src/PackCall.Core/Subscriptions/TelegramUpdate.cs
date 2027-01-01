namespace PackCall.Core.Subscriptions;

public sealed record TelegramUpdate(long UpdateId, long ChatId, string? Text, bool IsPrivate);

public sealed record TelegramRegistrationReply(long ChatId, string Text);

public sealed record TelegramContactLinkResult(Guid? ContactId, bool Conflict);