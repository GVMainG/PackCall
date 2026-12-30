namespace PackCall.Core.Exceptions;

public sealed class CampaignExpiredException()
    : DomainException("Срок отправки истёк. Подтвердите актуальность сообщения.");
