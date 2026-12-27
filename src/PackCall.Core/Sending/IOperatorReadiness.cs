namespace PackCall.Core.Sending;

// Keyed-маркер готовности пары; модуль публикует его под своим OperatorKey.
public interface IOperatorReadiness
{
    bool IsReady { get; }
}
