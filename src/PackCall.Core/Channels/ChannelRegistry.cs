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

    public static IChannel Resolve(string name)
    {
        lock (Gate)
            return Discovered().GetValueOrDefault(name)
                ?? throw new ContactValidationException("Неизвестный канал контакта.");
    }

    // Хук для тестов: пробный канал живёт до снятия регистрации.
    public static IDisposable Register(IChannel channel)
    {
        lock (Gate)
        {
            return new Registration(Add(Discovered(), channel));
        }
    }

    // Вызывается только под Gate.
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
