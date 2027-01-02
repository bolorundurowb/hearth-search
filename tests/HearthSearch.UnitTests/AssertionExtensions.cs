using OmniAssert;

namespace System.Linq;

internal static class AssertionExtensions
{
    public static T RequireSingle<T>(this IEnumerable<T> source)
    {
        var items = source.ToArray();
        Ensure.Must((IEnumerable<T>)items).HaveCount(1);
        return items[0];
    }

    public static T RequireType<T>(this object? value)
    {
        Ensure.Must(value).BeOfType<T>();
        return (T)value!;
    }
}
