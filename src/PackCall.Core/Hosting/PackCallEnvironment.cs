namespace PackCall.Core.Hosting;

/// <summary>Типизированное окружение хоста: test — только эмуляторы, prod — реальный транспорт.</summary>
public enum PackCallEnvironment
{
    Test,
    Prod
}
