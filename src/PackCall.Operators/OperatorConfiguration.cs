using System.Globalization;
using Microsoft.Extensions.Configuration;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators;

/// <summary>Хранит значение конфигурации и полный ключ пути, откуда оно прочитано.</summary>
internal readonly record struct OperatorConfigurationValue(string? Value, string Key);

/// <summary>
/// Читает настройки операторов из канонической секции Operators:&lt;channel&gt;:&lt;name&gt; и legacy-псевдонимов и выявляет конфликты между ними. Короткие legacy-пути принадлежат только встроенным парам.
/// </summary>
internal static class OperatorConfiguration
{
    private static readonly IReadOnlyDictionary<OperatorKey, string> LegacyAliases =
        new Dictionary<OperatorKey, string>
        {
            [new OperatorKey(ContactChannel.Email, "EmailMockAgnostic")] = "Operators:EmailMockAgnostic",
            [new OperatorKey(ContactChannel.Email, "EmailMockAgnosticHttp")] = "Operators:EmailMockAgnosticHttp",
            [new OperatorKey(ContactChannel.Telegram, "telegram-bot")] = "Operators:telegram-bot"
        };

    /// <summary>Возвращает канонический путь секции Operators:канал:имя для пары.</summary>
    internal static string CanonicalSection(OperatorKey key) => $"Operators:{key.Channel}:{key.Name}";

    /// <summary>Возвращает legacy-псевдоним секции пары или null, если его нет.</summary>
    internal static string? LegacyAliasSection(OperatorKey key) =>
        LegacyAliases.TryGetValue(key, out var alias) ? alias : null;

    /// <summary>Перечисляет канонический путь секции и legacy-псевдоним, если он есть.</summary>
    internal static IEnumerable<string> SectionPaths(OperatorKey key)
    {
        yield return CanonicalSection(key);
        if (LegacyAliasSection(key) is { } alias)
            yield return alias;
    }

    /// <summary>Читает параметр из канонической секции или псевдонима, возвращая значение и полный ключ.</summary>
    internal static OperatorConfigurationValue GetValue(IConfiguration configuration, OperatorKey key,
        string parameter, string? legacyKey = null)
    {
        foreach (var section in SectionPaths(key))
        {
            var fullKey = $"{section}:{parameter}";
            if (configuration[fullKey] is { } value)
                return new(value, fullKey);
        }
        if (legacyKey is not null)
            return new(configuration[legacyKey], legacyKey);
        return new(null, $"{CanonicalSection(key)}:{parameter}");
    }

    /// <summary>Читает флаг Enabled с запасным значением; некорректный флаг даёт PackCallConfigurationException.</summary>
    internal static bool EnabledFlag(IConfiguration configuration, OperatorKey key, bool fallback = false)
    {
        var raw = GetValue(configuration, key, "Enabled");
        if (raw.Value is null) return fallback;
        if (!bool.TryParse(raw.Value.Trim(), out var enabled))
            throw new PackCallConfigurationException($"{raw.Key}: invalid or missing configuration.");
        return enabled;
    }

    /// <summary>Проверяет уникальность путей конфигурации и конфликты канонических секций с псевдонимами.</summary>
    internal static void Validate(IConfiguration configuration, IReadOnlyList<IOperatorModule> ordered)
    {
        var paths = new Dictionary<string, OperatorKey>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in ordered)
        {
            var path = CanonicalSection(module.Key);
            if (paths.TryGetValue(path, out var existing))
                throw new PackCallConfigurationException(
                    $"Operator configuration paths '{CanonicalSection(existing)}' and '{path}' collide ignoring case.");
            paths.Add(path, module.Key);
            if (LegacyAliasSection(module.Key) is { } alias)
                ValidateConflicts(configuration, path, alias);
        }
    }

    /// <summary>Сравнивает листья канонической секции и псевдонима; конфликт даёт PackCallConfigurationException.</summary>
    private static void ValidateConflicts(IConfiguration configuration, string canonical, string alias)
    {
        var canonicalSection = configuration.GetSection(canonical);
        var aliasSection = configuration.GetSection(alias);
        if (!canonicalSection.Exists() || !aliasSection.Exists()) return;
        var canonicalLeaves = ReadLeaves(canonicalSection);
        var aliasLeaves = ReadLeaves(aliasSection);
        // Сравниваем только имена листьев; значения никогда не попадают в текст ошибки.
        foreach (var (name, value) in canonicalLeaves)
            if (aliasLeaves.TryGetValue(name, out var other)
                && !ValuesEqual(name, value, other))
                throw new PackCallConfigurationException(
                    $"Operator configuration conflict between '{canonical}:{name}' and '{alias}:{name}'.");
    }

    /// <summary>Сравнивает значения параметра с учётом его типа: флаг, таймаут, URL или строка.</summary>
    private static bool ValuesEqual(string name, string left, string right)
    {
        if (name.Equals("Enabled", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SimulateErrors", StringComparison.OrdinalIgnoreCase))
            return bool.TryParse(left.Trim(), out var leftBool) && bool.TryParse(right.Trim(), out var rightBool)
                ? leftBool == rightBool
                : string.Equals(left, right, StringComparison.Ordinal);
        if (name.Equals("TimeoutSeconds", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(left, NumberStyles.Float, CultureInfo.InvariantCulture, out var leftSeconds)
            && double.TryParse(right, NumberStyles.Float, CultureInfo.InvariantCulture, out var rightSeconds))
            return leftSeconds.Equals(rightSeconds);
        if (name.Equals("Url", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(left.Trim(), UriKind.Absolute, out var leftUri)
            && Uri.TryCreate(right.Trim(), UriKind.Absolute, out var rightUri))
            return leftUri.Equals(rightUri);
        return string.Equals(left.Trim(), right.Trim(), StringComparison.Ordinal);
    }

    /// <summary>Собирает листья секции конфигурации в словарь путей и значений.</summary>
    private static Dictionary<string, string> ReadLeaves(IConfigurationSection section)
    {
        var leaves = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<(IConfigurationSection Section, string Prefix)>();
        pending.Push((section, ""));
        while (pending.Count > 0)
        {
            var (current, prefix) = pending.Pop();
            foreach (var child in current.GetChildren())
            {
                var path = prefix.Length == 0 ? child.Key : $"{prefix}:{child.Key}";
                if (child.Value is not null)
                    leaves[path] = child.Value;
                else if (child.GetChildren().Any())
                    pending.Push((child, path));
            }
        }
        return leaves;
    }
}
