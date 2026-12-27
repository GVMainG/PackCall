using PackCall.Core.Exceptions;

namespace PackCall.Core.Channels;

/// <summary>
/// Предоставляет реестр каналов: при первом обращении обнаруживает стратегии сборки Core и разрешает канал по имени со сравнением Ordinal.
/// </summary>
public static class ChannelRegistry
{
    private static readonly object Gate = new();
    private static Dictionary<string, IChannel>? _channels;

    public static IReadOnlyList<string> Names
    {
        get
        {
            lock (Gate)
                return Discovered().Keys.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>Возвращает стратегию канала по имени или бросает ContactValidationException для неизвестного канала.</summary>
    public static IChannel Resolve(string name)
    {
        lock (Gate)
            return Discovered().GetValueOrDefault(name)
                ?? throw new ContactValidationException("Неизвестный канал контакта.");
    }

    /// <summary>
    /// Регистрирует пробный канал для тестов и возвращает дескриптор, снимающий регистрацию при освобождении.
    /// </summary>
    public static IDisposable Register(IChannel channel)
    {
        lock (Gate)
        {
            return new Registration(Add(Discovered(), channel));
        }
    }

    /// <summary>
    /// Обнаруживает реализации IChannel в сборке Core при первом обращении; вызывается только под блокировкой Gate.
    /// </summary>
    private static Dictionary<string, IChannel> Discovered()
    {
        if (_channels is not null)
            return _channels;
        var discovered = new Dictionary<string, IChannel>(StringComparer.Ordinal);
        foreach (var type in typeof(ChannelRegistry).Assembly.GetTypes())
        {
            if (type.IsAbstract || type.IsInterface || !typeof(IChannel).IsAssignableFrom(type) ||
                type.GetConstructor(Type.EmptyTypes) is null)
                continue;
            Add(discovered, (IChannel)Activator.CreateInstance(type)!);
        }
        _channels = discovered;
        return discovered;
    }

    /// <summary>
    /// Добавляет канал в словарь, проверяя имя; бросает InvalidOperationException при недопустимом или повторяющемся имени.
    /// </summary>
    private static string Add(Dictionary<string, IChannel> channels, IChannel channel)
    {
        var name = channel.Name;
        if (!ChannelStorageText.IsValid(name, 32))
            throw new InvalidOperationException("Имя канала должно содержать от 1 до 32 корректных символов Unicode, включая непробельный символ. U+0000 запрещён.");
        if (!channels.TryAdd(name, channel))
            throw new InvalidOperationException($"Канал '{name}' уже зарегистрирован.");
        return name;
    }

    /// <summary>Снимает пробный канал с регистрации в реестре при освобождении.</summary>
    private sealed class Registration(string? name) : IDisposable
    {
        /// <summary>Снимает пробный канал с регистрации; повторное освобождение не выполняет действий.</summary>
        public void Dispose()
        {
            lock (Gate)
            {
                if (name is null)
                    return;
                Discovered().Remove(name);
                name = null;
            }
        }
    }
}
