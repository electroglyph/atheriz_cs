using System.Reflection;

namespace Atheriz.Core.Commands.LoggedIn;

internal static class CustomObjectMembers
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly;

    internal static IEnumerable<(string name, object? value, bool isProperty)> Read(GameObject obj)
    {
        foreach (var type in GameTypes(obj))
        {
            foreach (var property in type.GetProperties(Members))
                if (property.GetMethod?.IsPublic == true && property.GetIndexParameters().Length == 0 && IsVisible(property.Name))
                    yield return (property.Name, ReadValue(() => property.GetValue(obj)), true);
            foreach (var field in type.GetFields(Members))
                if (IsVisible(field.Name))
                    yield return (field.Name, ReadValue(() => field.GetValue(obj)), false);
        }
    }

    internal static PropertyInfo? FindProperty(GameObject obj, string name)
    {
        if (!IsVisible(name) || SetHelper.IsProtected(name)) return null;
        var pascal = name == name.ToLowerInvariant()
            ? string.Concat(name.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(part => char.ToUpperInvariant(part[0]) + part[1..]))
            : name;
        foreach (var type in GameTypes(obj))
        {
            var property = type.GetProperty(name, Members) ?? type.GetProperty(pascal, Members);
            if (property is not null && IsVisible(property.Name) && !SetHelper.IsProtected(property.Name)
                && property.GetIndexParameters().Length == 0) return property;
        }
        return null;
    }

    internal static void Write(GameObject obj, PropertyInfo property, object? value)
    {
        if (property.SetMethod?.IsPublic != true) throw new InvalidOperationException();
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        var converted = value is null || type.IsInstanceOfType(value)
            ? value : Convert.ChangeType(value, type, System.Globalization.CultureInfo.InvariantCulture);
        property.SetValue(obj, converted);
        obj.IsModified = true;
    }

    private static IEnumerable<Type> GameTypes(GameObject obj)
    {
        for (var type = obj.GetType(); type is not null && type != typeof(GameObject); type = type.BaseType)
            if (type.Assembly != typeof(GameObject).Assembly) yield return type;
    }

    private static bool IsVisible(string name) =>
        !name.Contains("password", StringComparison.OrdinalIgnoreCase)
        && !name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        && !name.Contains("token", StringComparison.OrdinalIgnoreCase);

    private static object? ReadValue(Func<object?> read)
    {
        try { return read(); }
        catch (Exception) { return "<error>"; }
    }
}
