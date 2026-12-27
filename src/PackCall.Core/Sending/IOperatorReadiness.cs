namespace PackCall.Core.Sending;

/// <summary>Определяет маркер готовности пары канал/оператор, публикуемый модулем под своим ключом.</summary>
public interface IOperatorReadiness
{
    bool IsReady { get; }
}
