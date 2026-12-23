namespace Civiti.Application.Mapping;

public static class EnumNames
{
    /// <summary>
    /// Finds an enum value by name, in any case. Null for anything else. Unlike
    /// <see cref="Enum.TryParse{TEnum}(string, bool, out TEnum)"/> it does not accept numbers
    /// ("7") or lists ("pothole,waste"), which would quietly turn into some other value.
    /// </summary>
    public static T? Find<T>(string? name) where T : struct, Enum
    {
        foreach (T value in Enum.GetValues<T>())
        {
            if (string.Equals(value.ToString(), name?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }
}
