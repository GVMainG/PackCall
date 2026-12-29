namespace PackCall.Migrator;

/// <summary>Разбор аргументов запуска Migrator; сохранённая конфигурация подтверждением не считается.</summary>
public static class MigratorArguments
{
    private const string Key = "--confirm-environment";
    private const string Prefix = Key + "=";

    /// <summary>Ровно один аргумент --confirm-environment=&lt;value&gt; возвращает сырое значение;
    /// отсутствие, иная форма того же ключа или повтор дают null.</summary>
    public static string? ConfirmEnvironment(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? value = null;
        var seen = false;
        foreach (var arg in args)
        {
            if (!arg.StartsWith(Key, StringComparison.Ordinal))
                continue;
            if (!arg.StartsWith(Prefix, StringComparison.Ordinal) || seen)
                return null;
            seen = true;
            value = arg[Prefix.Length..];
        }
        return value;
    }
}
