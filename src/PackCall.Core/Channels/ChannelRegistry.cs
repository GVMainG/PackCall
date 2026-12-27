using PackCall.Core.Exceptions;

namespace PackCall.Core.Channels;

// Реестр каналов: при первом обращении обнаруживает стратегии в сборке Core, имена сравниваются Ordinal.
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
            var name = channel.Name;
            if (!Discovered().TryAdd(name, channel))
                throw new InvalidOperationException($"Канал '{name}' уже зарегистрирован.");
            return new Registration(name);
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
            var channel = (IChannel)Activator.CreateInstance(type)!;
            if (!discovered.TryAdd(channel.Name, channel))
                throw new InvalidOperationException($"Канал '{channel.Name}' уже зарегистрирован.");
        }
        _channels = discovered;
        return discovered;
    }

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
